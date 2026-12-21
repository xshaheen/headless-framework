// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Headless.Emails;
using Headless.Emails.Resend;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class ResendEmailSenderTests : TestBase
{
    private const string _ApiKey = "fake-resend-api-key";

    [Fact]
    public async Task should_send_single_email_with_all_transactional_fields_and_return_provider_message_id()
    {
        // given
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(
            async (req, ct) =>
            {
                capturedRequest = req;
                capturedBody = await req.Content!.ReadAsStringAsync(ct);

                return _JsonResponse(HttpStatusCode.OK, """{"id":"msg-001"}""");
            }
        );
        var sender = _CreateSender(handler);

        var request = new SendSingleEmailRequest
        {
            From = new EmailRequestAddress("from@example.com", "Acme Team"),
            Destination = new EmailRequestDestination
            {
                ToAddresses = [new EmailRequestAddress("to@example.com", "Alice")],
                CcAddresses = [new EmailRequestAddress("cc@example.com")],
                BccAddresses = [new EmailRequestAddress("bcc@example.com")],
            },
            ReplyTo = [new EmailRequestAddress("reply@example.com", "Support")],
            Subject = "Invoice #42",
            MessageHtml = "<p>Hi <img src=\"cid:logo\" /></p>",
            MessageText = "Hi",
            Headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["List-Unsubscribe"] = "<mailto:unsub@example.com>",
                ["X-Entity-Ref-ID"] = "inv-42",
            },
            Tags = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["category"] = "billing",
                ["env"] = "prod",
            },
            IdempotencyKey = "invoice-42-send-1",
            Attachments =
            [
                new EmailRequestAttachment
                {
                    Name = "logo.png",
                    File = new byte[] { 1, 2, 3, 4 },
                    ContentType = "image/png",
                    ContentId = "<logo>",
                },
                new EmailRequestAttachment { Name = "invoice.pdf", File = "pdf-bytes"u8.ToArray() },
            ],
        };

        // when
        var response = await sender.SendAsync(request, AbortToken);

        // then
        response.Success.Should().BeTrue();
        response.ProviderMessageId.Should().Be("msg-001");
        response.FailureError.Should().BeNull();
        response.FailureKind.Should().Be(EmailFailureKind.None);

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Method.Should().Be(HttpMethod.Post);
        capturedRequest.RequestUri.Should().Be(new Uri("https://api.resend.com/emails"));
        capturedRequest.Headers.Authorization!.Scheme.Should().Be("Bearer");
        capturedRequest.Headers.Authorization.Parameter.Should().Be(_ApiKey);
        capturedRequest
            .Headers.GetValues("Idempotency-Key")
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be("invoice-42-send-1");

        using var json = JsonDocument.Parse(capturedBody!);
        var root = json.RootElement;
        root.GetProperty("from").GetString().Should().Contain("from@example.com");
        root.GetProperty("to")
            .EnumerateArray()
            .Select(static x => x.GetString())
            .Should()
            .ContainSingle(x => x!.Contains("to@example.com"));
        root.GetProperty("cc").EnumerateArray().Select(static x => x.GetString()).Should().Equal("cc@example.com");
        root.GetProperty("bcc").EnumerateArray().Select(static x => x.GetString()).Should().Equal("bcc@example.com");
        root.GetProperty("reply_to")
            .EnumerateArray()
            .Select(static x => x.GetString())
            .Should()
            .ContainSingle(x => x!.Contains("reply@example.com"));
        root.GetProperty("subject").GetString().Should().Be("Invoice #42");
        root.GetProperty("html").GetString().Should().Be("<p>Hi <img src=\"cid:logo\" /></p>");
        root.GetProperty("text").GetString().Should().Be("Hi");
        root.GetProperty("headers")
            .GetProperty("List-Unsubscribe")
            .GetString()
            .Should()
            .Be("<mailto:unsub@example.com>");
        root.GetProperty("headers").GetProperty("X-Entity-Ref-ID").GetString().Should().Be("inv-42");

        var tags = root.GetProperty("tags")
            .EnumerateArray()
            .ToDictionary(
                static x => x.GetProperty("name").GetString()!,
                static x => x.GetProperty("value").GetString()!,
                StringComparer.Ordinal
            );
        tags.Should().Contain(new KeyValuePair<string, string>("category", "billing"));
        tags.Should().Contain(new KeyValuePair<string, string>("env", "prod"));

        var attachments = root.GetProperty("attachments").EnumerateArray().ToList();
        attachments.Should().HaveCount(2);
        attachments[0].GetProperty("filename").GetString().Should().Be("logo.png");
        attachments[0].GetProperty("content").GetString().Should().Be(Convert.ToBase64String([1, 2, 3, 4]));
        attachments[0].GetProperty("content_type").GetString().Should().Be("image/png");
        attachments[0].GetProperty("content_id").GetString().Should().Be("logo");
        attachments[1].GetProperty("filename").GetString().Should().Be("invoice.pdf");
        attachments[1].TryGetProperty("content_id", out _).Should().BeFalse();
        attachments[1].TryGetProperty("content_type", out _).Should().BeFalse();
    }

    [Fact]
    public async Task should_reject_idempotency_key_longer_than_256_chars_without_calling_http()
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(
            (_, _) =>
            {
                calls++;

                return Task.FromResult(_JsonResponse(HttpStatusCode.OK, """{"id":"msg-1"}"""));
            }
        );
        var sender = _CreateSender(handler);

        var request = _Request() with { IdempotencyKey = new string('a', 257) };

        var response = await sender.SendAsync(request, AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(EmailFailureKind.MessageRejected);
        calls.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limit_exceeded", EmailFailureKind.RateLimited)]
    [InlineData(HttpStatusCode.TooManyRequests, "daily_quota_exceeded", EmailFailureKind.QuotaExceeded)]
    [InlineData(HttpStatusCode.TooManyRequests, "monthly_quota_exceeded", EmailFailureKind.QuotaExceeded)]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_api_key", EmailFailureKind.AuthFailure)]
    [InlineData(HttpStatusCode.Forbidden, "restricted_api_key", EmailFailureKind.AuthFailure)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "service_unavailable", EmailFailureKind.Transient)]
    [InlineData(HttpStatusCode.Conflict, "concurrent_idempotent_requests", EmailFailureKind.Transient)]
    [InlineData(HttpStatusCode.Conflict, "invalid_idempotent_request", EmailFailureKind.MessageRejected)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "validation_error", EmailFailureKind.MessageRejected)]
    [InlineData(HttpStatusCode.BadRequest, "invalid_idempotency_key", EmailFailureKind.MessageRejected)]
    [InlineData(HttpStatusCode.InternalServerError, "application_error", EmailFailureKind.Unknown)]
    public async Task should_classify_resend_error_responses(
        HttpStatusCode statusCode,
        string errorName,
        EmailFailureKind expectedKind
    )
    {
        var handler = new StubHttpMessageHandler(
            (_, _) =>
                Task.FromResult(
                    _JsonResponse(
                        statusCode,
                        $$"""{"statusCode":{{(int)statusCode}},"name":"{{errorName}}","message":"Resend failed: {{errorName}}"}"""
                    )
                )
        );
        var sender = _CreateSender(handler);

        var response = await sender.SendAsync(_Request(), AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(expectedKind);
        response.FailureError.Should().Be($"Resend failed: {errorName}");
    }

    [Fact]
    public async Task should_return_failed_when_error_response_is_non_json()
    {
        var handler = new StubHttpMessageHandler(
            (_, _) =>
                Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent("<html>bad gateway</html>", Encoding.UTF8, "text/html"),
                    }
                )
        );
        var sender = _CreateSender(handler);

        var response = await sender.SendAsync(_Request(), AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(EmailFailureKind.Transient);
        response.FailureError.Should().Contain("503");
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("""{"id":""}""")]
    [InlineData("""{}""")]
    public async Task should_return_failed_when_success_response_is_malformed_or_missing_id(string body)
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(_JsonResponse(HttpStatusCode.OK, body)));
        var sender = _CreateSender(handler);

        var response = await sender.SendAsync(_Request(), AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(EmailFailureKind.Unknown);
    }

    [Fact]
    public async Task should_classify_pre_send_connection_error_as_transient()
    {
        var handler = new StubHttpMessageHandler(
            (_, _) =>
                Task.FromException<HttpResponseMessage>(
                    new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused")
                )
        );
        var sender = _CreateSender(handler);

        var response = await sender.SendAsync(_Request(), AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(EmailFailureKind.Transient);
    }

    [Fact]
    public async Task should_propagate_caller_cancellation()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHttpMessageHandler(
            (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();

                return Task.FromResult(_JsonResponse(HttpStatusCode.OK, """{"id":"msg-1"}"""));
            }
        );
        var sender = _CreateSender(handler);

        var act = async () => await sender.SendAsync(_Request(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_map_permissive_batch_partial_failures_in_request_order()
    {
        // given
        HttpRequestMessage? capturedRequest = null;
        var handler = new StubHttpMessageHandler(
            (req, _) =>
            {
                capturedRequest = req;

                return Task.FromResult(
                    _JsonResponse(
                        HttpStatusCode.OK,
                        """
                        {
                          "data": [{"id": "id-0"}, {"id": "id-2"}],
                          "errors": [{"index": 1, "message": "Invalid to address"}]
                        }
                        """
                    )
                );
            }
        );
        var sender = _CreateSender(handler);

        var batch = new SendBatchEmailRequest
        {
            Emails = [_Request("a@example.com"), _Request("bad@example.com"), _Request("c@example.com")],
            IdempotencyKey = "batch-123",
        };

        // when
        var response = await sender.SendBatchAsync(batch, AbortToken);

        // then
        capturedRequest!.RequestUri.Should().Be(new Uri("https://api.resend.com/emails/batch"));
        capturedRequest
            .Headers.GetValues("x-batch-validation")
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be("permissive");
        capturedRequest.Headers.GetValues("Idempotency-Key").Should().ContainSingle().Which.Should().Be("batch-123");

        response.AllSucceeded.Should().BeFalse();
        response.AnySucceeded.Should().BeTrue();
        response.SuccessCount.Should().Be(2);
        response.FailureCount.Should().Be(1);
        response.Results.Should().HaveCount(3);

        response.Results[0].Success.Should().BeTrue();
        response.Results[0].ProviderMessageId.Should().Be("id-0");

        response.Results[1].Success.Should().BeFalse();
        response.Results[1].FailureError.Should().Be("Invalid to address");
        response.Results[1].FailureKind.Should().Be(EmailFailureKind.MessageRejected);

        response.Results[2].Success.Should().BeTrue();
        response.Results[2].ProviderMessageId.Should().Be("id-2");
    }

    [Fact]
    public async Task should_send_strict_validation_header_when_strict_mode_requested()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new StubHttpMessageHandler(
            (req, _) =>
            {
                capturedRequest = req;

                return Task.FromResult(
                    _JsonResponse(
                        HttpStatusCode.UnprocessableEntity,
                        """{"statusCode":422,"name":"validation_error","message":"Batch item 1 invalid"}"""
                    )
                );
            }
        );
        var sender = _CreateSender(handler);

        var batch = new SendBatchEmailRequest
        {
            Emails = [_Request("a@example.com"), _Request("b@example.com")],
            ValidationMode = EmailBatchValidationMode.Strict,
        };

        var response = await sender.SendBatchAsync(batch, AbortToken);

        capturedRequest!.Headers.GetValues("x-batch-validation").Should().ContainSingle().Which.Should().Be("strict");
        response.AllSucceeded.Should().BeFalse();
        response.AnySucceeded.Should().BeFalse();
        response.FailureCount.Should().Be(2);
        response
            .Results.Should()
            .AllSatisfy(r =>
            {
                r.FailureKind.Should().Be(EmailFailureKind.MessageRejected);
                r.FailureError.Should().Be("Batch item 1 invalid");
            });
    }

    [Fact]
    public async Task should_reject_batch_containing_attachments_without_calling_http()
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(
            (_, _) =>
            {
                calls++;

                return Task.FromResult(_JsonResponse(HttpStatusCode.OK, """{"data":[{"id":"1"}]}"""));
            }
        );
        var sender = _CreateSender(handler);

        var batch = new SendBatchEmailRequest
        {
            Emails =
            [
                _Request("a@example.com"),
                _Request("b@example.com") with
                {
                    Attachments = [new EmailRequestAttachment { Name = "a.txt", File = "hi"u8.ToArray() }],
                },
            ],
        };

        var response = await sender.SendBatchAsync(batch, AbortToken);

        calls.Should().Be(0);
        response.AllSucceeded.Should().BeFalse();
        response.FailureCount.Should().Be(2);
        response.Results.Should().AllSatisfy(r => r.FailureKind.Should().Be(EmailFailureKind.MessageRejected));
    }

    [Fact]
    public async Task should_reject_strict_batch_exceeding_100_emails_without_calling_http()
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(
            (_, _) =>
            {
                calls++;

                return Task.FromResult(_JsonResponse(HttpStatusCode.OK, """{"data":[]}"""));
            }
        );
        var sender = _CreateSender(handler);

        var batch = new SendBatchEmailRequest
        {
            Emails = Enumerable.Range(0, 101).Select(i => _Request($"u{i}@example.com")).ToList(),
            ValidationMode = EmailBatchValidationMode.Strict,
        };

        var response = await sender.SendBatchAsync(batch, AbortToken);

        calls.Should().Be(0);
        response.FailureCount.Should().Be(101);
        response.Results.Should().AllSatisfy(r => r.FailureKind.Should().Be(EmailFailureKind.MessageRejected));
    }

    [Fact]
    public async Task should_chunk_permissive_batch_over_100_emails_with_derived_idempotency_keys()
    {
        var capturedKeys = new List<string>();
        var chunkSizes = new List<int>();
        var handler = new StubHttpMessageHandler(
            async (req, ct) =>
            {
                capturedKeys.Add(req.Headers.GetValues("Idempotency-Key").Single());
                var body = await req.Content!.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var count = doc.RootElement.GetArrayLength();
                chunkSizes.Add(count);

                var ids = string.Join(
                    ',',
                    Enumerable.Range(0, count).Select(i => $$"""{"id":"chunk-{{chunkSizes.Count - 1}}-{{i}}"}""")
                );

                return _JsonResponse(HttpStatusCode.OK, $$"""{"data":[{{ids}}]}""");
            }
        );
        var sender = _CreateSender(handler);

        var batch = new SendBatchEmailRequest
        {
            Emails = Enumerable.Range(0, 105).Select(i => _Request($"u{i}@example.com")).ToList(),
            IdempotencyKey = "bulk-run",
        };

        var response = await sender.SendBatchAsync(batch, AbortToken);

        chunkSizes.Should().Equal(100, 5);
        capturedKeys.Should().Equal("bulk-run:0", "bulk-run:1");
        response.AllSucceeded.Should().BeTrue();
        response.SuccessCount.Should().Be(105);
        response.Results[0].ProviderMessageId.Should().Be("chunk-0-0");
        response.Results[100].ProviderMessageId.Should().Be("chunk-1-0");
        response.Results[104].ProviderMessageId.Should().Be("chunk-1-4");
    }

    [Fact]
    public async Task should_short_circuit_remaining_chunks_on_auth_failure()
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(
            (_, _) =>
            {
                calls++;

                return Task.FromResult(
                    _JsonResponse(
                        HttpStatusCode.Unauthorized,
                        """{"statusCode":401,"name":"invalid_api_key","message":"API key is invalid"}"""
                    )
                );
            }
        );
        var sender = _CreateSender(handler);

        var batch = new SendBatchEmailRequest
        {
            Emails = Enumerable.Range(0, 150).Select(i => _Request($"u{i}@example.com")).ToList(),
        };

        var response = await sender.SendBatchAsync(batch, AbortToken);

        calls.Should().Be(1);
        response.FailureCount.Should().Be(150);
        response.Results.Should().AllSatisfy(r => r.FailureKind.Should().Be(EmailFailureKind.AuthFailure));
    }

    private static ResendEmailSender _CreateSender(
        HttpMessageHandler handler,
        string baseUrl = "https://api.resend.com"
    )
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));

        var monitor = Substitute.For<IOptionsMonitor<ResendEmailOptions>>();
        monitor.Get(Arg.Any<string?>()).Returns(new ResendEmailOptions { ApiKey = _ApiKey, BaseUrl = baseUrl });

        return new ResendEmailSender(
            factory,
            SetupResend.HttpClientName,
            monitor,
            optionsName: null,
            NullLogger<ResendEmailSender>.Instance
        );
    }

    private static SendSingleEmailRequest _Request(string to = "to@example.com")
    {
        return new SendSingleEmailRequest
        {
            From = "from@example.com",
            Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress(to)] },
            Subject = "Hello",
            MessageText = "Body",
        };
    }

    private static HttpResponseMessage _JsonResponse(HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder
    ) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            return responder(request, cancellationToken);
        }
    }
}
