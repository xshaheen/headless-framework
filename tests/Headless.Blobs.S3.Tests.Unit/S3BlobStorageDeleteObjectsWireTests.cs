// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using System.Xml.Linq;
using Amazon.Runtime;
using Amazon.S3;
using Headless.Blobs;
using Headless.Blobs.S3;
using Headless.IO;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class S3BlobStorageDeleteObjectsWireTests : TestBase
{
    private static readonly XNamespace _S3Ns = "http://s3.amazonaws.com/doc/2006-03-01/";

    private static S3BlobStorage _CreateStorage(Func<HttpRequestMessage, string, HttpResponseMessage> respond)
    {
        var handler = new StubHttpMessageHandler(respond);
        var config = new AmazonS3Config
        {
            ServiceURL = "http://localhost:9000",
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            MaxErrorRetry = 0,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            HttpClientFactory = new StubHttpClientFactory(handler),
        };

        return new S3BlobStorage(
            new AmazonS3Client(new BasicAWSCredentials("access", "secret"), config),
            new MimeTypeProvider(),
            TimeProvider.System,
            new OptionsWrapper<S3BlobStorageOptions>(new S3BlobStorageOptions()),
            new S3BlobNamingNormalizer()
        );
    }

    private static HttpResponseMessage _XmlResponse(string xml, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };

    private static HttpResponseMessage _ListPage(string[] keys, string? nextContinuationToken = null)
    {
        List<object> elements =
        [
            new XElement(_S3Ns + "Name", "bucket"),
            new XElement(_S3Ns + "IsTruncated", nextContinuationToken is not null ? "true" : "false"),
        ];

        if (nextContinuationToken is not null)
        {
            elements.Add(new XElement(_S3Ns + "NextContinuationToken", nextContinuationToken));
        }

        foreach (var key in keys)
        {
            elements.Add(new XElement(_S3Ns + "Contents", new XElement(_S3Ns + "Key", key)));
        }

        var doc = new XDocument(new XElement(_S3Ns + "ListBucketResult", elements));

        return _XmlResponse(doc.ToString(SaveOptions.DisableFormatting));
    }

    private static HttpResponseMessage _DeleteResult(
        IEnumerable<string> deleted,
        IEnumerable<(string Key, string Code, string Message)> errors
    )
    {
        List<object> elements = [];

        foreach (var key in deleted)
        {
            elements.Add(new XElement(_S3Ns + "Deleted", new XElement(_S3Ns + "Key", key)));
        }

        foreach (var (key, code, message) in errors)
        {
            elements.Add(
                new XElement(
                    _S3Ns + "Error",
                    new XElement(_S3Ns + "Key", key),
                    new XElement(_S3Ns + "Code", code),
                    new XElement(_S3Ns + "Message", message)
                )
            );
        }

        var doc = new XDocument(new XElement(_S3Ns + "DeleteResult", elements));

        return _XmlResponse(doc.ToString(SaveOptions.DisableFormatting));
    }

    private static HttpResponseMessage _ErrorResponse(HttpStatusCode status, string code, string message)
    {
        var doc = new XDocument(new XElement("Error", new XElement("Code", code), new XElement("Message", message)));

        return _XmlResponse(doc.ToString(SaveOptions.DisableFormatting), status);
    }

    private static string[] _ParseDeleteRequestKeys(string body)
    {
        var doc = XDocument.Parse(body);

        return
        [
            .. doc.Descendants()
                .Where(static e => string.Equals(e.Name.LocalName, "Key", StringComparison.Ordinal))
                .Select(static e => e.Value),
        ];
    }

    [Fact]
    public async Task bulk_delete_reports_only_the_refused_key_as_failed_when_s3_returns_partial_delete_errors()
    {
        await using var sut = _CreateStorage(
            (request, body) =>
            {
                if (request.Method == HttpMethod.Head)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                if (
                    request.Method == HttpMethod.Post
                    && request.RequestUri!.Query.Contains("delete", StringComparison.Ordinal)
                )
                {
                    var keys = _ParseDeleteRequestKeys(body);
                    keys.Should().BeEquivalentTo(["ok-1.txt", "refused.txt", "ok-2.txt"]);

                    return _DeleteResult(
                        deleted: ["ok-1.txt", "ok-2.txt"],
                        errors: [("refused.txt", "AccessDenied", "Access Denied")]
                    );
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            }
        );

        var results = await sut.BulkDeleteAsync("bucket", ["ok-1.txt", "refused.txt", "ok-2.txt"], AbortToken);

        results.Should().HaveCount(3);
        results[0].Path.Should().Be("ok-1.txt");
        results[0].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
        results[1].Path.Should().Be("refused.txt");
        results[1].Outcome.Should().Be(BlobBulkOutcome.Failed);
        results[2].Path.Should().Be("ok-2.txt");
        results[2].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
    }

    [Fact]
    public async Task bulk_delete_handles_duplicate_delete_errors_for_the_same_key()
    {
        await using var sut = _CreateStorage(
            (request, _) =>
            {
                if (request.Method == HttpMethod.Head)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                if (
                    request.Method == HttpMethod.Post
                    && request.RequestUri!.Query.Contains("delete", StringComparison.Ordinal)
                )
                {
                    return _DeleteResult(
                        deleted: ["ok.txt"],
                        errors:
                        [
                            ("refused.txt", "AccessDenied", "First refusal"),
                            ("refused.txt", "AccessDenied", "Duplicate refusal"),
                        ]
                    );
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            }
        );

        var results = await sut.BulkDeleteAsync("bucket", ["ok.txt", "refused.txt"], AbortToken);

        results.Should().HaveCount(2);
        results[0].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
        results[1].Outcome.Should().Be(BlobBulkOutcome.Failed);
    }

    [Fact]
    public async Task delete_all_continues_across_pages_and_succeeds_when_retry_deletes_the_refused_key()
    {
        List<string[]> deleteBatches = [];

        await using var sut = _CreateStorage(
            (request, body) =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    return request.RequestUri!.Query.Contains("continuation-token=page-2", StringComparison.Ordinal)
                        ? _ListPage(["b.txt", "c.txt"])
                        : _ListPage(["a.txt", "refused.txt"], nextContinuationToken: "page-2");
                }

                if (
                    request.Method == HttpMethod.Post
                    && request.RequestUri!.Query.Contains("delete", StringComparison.Ordinal)
                )
                {
                    var keys = _ParseDeleteRequestKeys(body);
                    deleteBatches.Add(keys);

                    return deleteBatches.Count switch
                    {
                        1 => _DeleteResult(deleted: ["a.txt"], errors: [("refused.txt", "InternalError", "Transient")]),
                        2 => _DeleteResult(deleted: ["refused.txt"], errors: []),
                        3 => _DeleteResult(deleted: ["b.txt", "c.txt"], errors: []),
                        _ => throw new InvalidOperationException("Too many delete requests."),
                    };
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            }
        );

        var deleted = await sut.DeleteAllAsync(new BlobQuery("bucket", pageSize: 2), AbortToken);

        deleted.Should().Be(4);
        deleteBatches.Should().HaveCount(3);
        deleteBatches[0].Should().Equal("a.txt", "refused.txt");
        deleteBatches[1].Should().Equal("refused.txt");
        deleteBatches[2].Should().Equal("b.txt", "c.txt");
    }

    [Fact]
    public async Task delete_all_continues_to_remaining_pages_and_aggregates_when_retry_still_refuses_key()
    {
        List<string[]> deleteBatches = [];

        await using var sut = _CreateStorage(
            (request, body) =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    return request.RequestUri!.Query.Contains("continuation-token=page-2", StringComparison.Ordinal)
                        ? _ListPage(["b.txt", "c.txt"])
                        : _ListPage(["a.txt", "refused.txt"], nextContinuationToken: "page-2");
                }

                if (
                    request.Method == HttpMethod.Post
                    && request.RequestUri!.Query.Contains("delete", StringComparison.Ordinal)
                )
                {
                    var keys = _ParseDeleteRequestKeys(body);
                    deleteBatches.Add(keys);

                    return deleteBatches.Count switch
                    {
                        1 => _DeleteResult(deleted: ["a.txt"], errors: [("refused.txt", "AccessDenied", "Denied")]),
                        2 => _DeleteResult(deleted: [], errors: [("refused.txt", "AccessDenied", "Denied")]),
                        3 => _DeleteResult(deleted: ["b.txt", "c.txt"], errors: []),
                        _ => throw new InvalidOperationException("Too many delete requests."),
                    };
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            }
        );

        var act = () => sut.DeleteAllAsync(new BlobQuery("bucket", pageSize: 2), AbortToken).AsTask();

        var assertion = await act.Should().ThrowAsync<AggregateException>();
        assertion.Which.InnerExceptions.Should().ContainSingle().Which.Message.Should().Contain("refused.txt");
        deleteBatches.Should().HaveCount(3);
        deleteBatches[2].Should().Equal("b.txt", "c.txt");
    }

    [Fact]
    public async Task delete_all_continues_to_remaining_pages_when_first_page_delete_fails_with_403()
    {
        List<string[]> deleteBatches = [];

        await using var sut = _CreateStorage(
            (request, body) =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    return request.RequestUri!.Query.Contains("continuation-token=page-2", StringComparison.Ordinal)
                        ? _ListPage(["c.txt", "d.txt"])
                        : _ListPage(["a.txt", "b.txt"], nextContinuationToken: "page-2");
                }

                if (
                    request.Method == HttpMethod.Post
                    && request.RequestUri!.Query.Contains("delete", StringComparison.Ordinal)
                )
                {
                    var keys = _ParseDeleteRequestKeys(body);
                    deleteBatches.Add(keys);

                    return deleteBatches.Count switch
                    {
                        1 => _ErrorResponse(HttpStatusCode.Forbidden, "AccessDenied", "Access Denied"),
                        2 => _DeleteResult(deleted: ["c.txt", "d.txt"], errors: []),
                        _ => throw new InvalidOperationException("Too many delete requests."),
                    };
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            }
        );

        var act = () => sut.DeleteAllAsync(new BlobQuery("bucket", pageSize: 2), AbortToken).AsTask();

        var assertion = await act.Should().ThrowAsync<AggregateException>();
        assertion
            .Which.InnerExceptions.Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<AmazonS3Exception>()
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        deleteBatches.Should().HaveCount(2);
        deleteBatches[1].Should().Equal("c.txt", "d.txt");
    }

    [Fact]
    public async Task delete_all_reports_first_response_errors_when_retry_request_fails_as_a_whole()
    {
        List<string[]> deleteBatches = [];

        await using var sut = _CreateStorage(
            (request, body) =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    return request.RequestUri!.Query.Contains("continuation-token=page-2", StringComparison.Ordinal)
                        ? _ListPage(["c.txt"])
                        : _ListPage(["a.txt", "refused.txt"], nextContinuationToken: "page-2");
                }

                if (
                    request.Method == HttpMethod.Post
                    && request.RequestUri!.Query.Contains("delete", StringComparison.Ordinal)
                )
                {
                    var keys = _ParseDeleteRequestKeys(body);
                    deleteBatches.Add(keys);

                    return deleteBatches.Count switch
                    {
                        1 => _DeleteResult(deleted: ["a.txt"], errors: [("refused.txt", "InternalError", "Transient")]),
                        2 => _ErrorResponse(HttpStatusCode.Forbidden, "AccessDenied", "Retry denied"),
                        3 => _DeleteResult(deleted: ["c.txt"], errors: []),
                        _ => throw new InvalidOperationException("Too many delete requests."),
                    };
                }

                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            }
        );

        var act = () => sut.DeleteAllAsync(new BlobQuery("bucket", pageSize: 2), AbortToken).AsTask();

        var assertion = await act.Should().ThrowAsync<AggregateException>();
        assertion
            .Which.InnerExceptions.Should()
            .ContainSingle()
            .Which.Message.Should()
            .Contain("refused.txt")
            .And.Contain("InternalError");
        deleteBatches.Should().HaveCount(3);
        deleteBatches[2].Should().Equal("c.txt");
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            return respond(request, body);
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        private readonly Lazy<HttpClient> _httpClient = new(() => new HttpClient(handler, disposeHandler: true));

        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => _httpClient.Value;

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => false;
    }
}
