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
        response.FailureCode.Should().Be(errorName);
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
        response.FailureCode.Should().BeNull();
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

    [Fact]
    public async Task should_surface_retry_after_from_delta_date_and_ratelimit_reset_headers()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 21, 16, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(fixedNow);

        // Case 1: Retry-After delta seconds
        var deltaHandler = new StubHttpMessageHandler(
            (_, _) =>
            {
                var resp = _JsonResponse(
                    HttpStatusCode.TooManyRequests,
                    """{"statusCode":429,"name":"rate_limit_exceeded","message":"Slow down"}"""
                );
                resp.Headers.TryAddWithoutValidation("Retry-After", "42");

                return Task.FromResult(resp);
            }
        );
        var deltaResponse = await _CreateSender(deltaHandler, timeProvider: clock).SendAsync(_Request(), AbortToken);
        deltaResponse.FailureKind.Should().Be(EmailFailureKind.RateLimited);
        deltaResponse.RetryAfter.Should().Be(TimeSpan.FromSeconds(42));

        // Case 2: Retry-After HTTP date (future and past clamped to zero)
        var dateHandler = new StubHttpMessageHandler(
            (_, _) =>
            {
                var resp = _JsonResponse(
                    HttpStatusCode.ServiceUnavailable,
                    """{"statusCode":503,"name":"service_unavailable","message":"Try later"}"""
                );
                resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                    fixedNow.AddSeconds(90)
                );

                return Task.FromResult(resp);
            }
        );
        var dateResponse = await _CreateSender(dateHandler, timeProvider: clock).SendAsync(_Request(), AbortToken);
        dateResponse.RetryAfter.Should().Be(TimeSpan.FromSeconds(90));

        // Case 3: ratelimit-reset fallback on 429 when Retry-After is absent
        var resetHandler = new StubHttpMessageHandler(
            (_, _) =>
            {
                var resp = _JsonResponse(
                    HttpStatusCode.TooManyRequests,
                    """{"statusCode":429,"name":"rate_limit_exceeded","message":"Slow down"}"""
                );
                resp.Headers.TryAddWithoutValidation("ratelimit-reset", "15");

                return Task.FromResult(resp);
            }
        );
        var resetResponse = await _CreateSender(resetHandler, timeProvider: clock).SendAsync(_Request(), AbortToken);
        resetResponse.RetryAfter.Should().Be(TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, EmailFailureKind.RateLimited)]
    [InlineData(HttpStatusCode.Unauthorized, EmailFailureKind.AuthFailure)]
    [InlineData(HttpStatusCode.Forbidden, EmailFailureKind.AuthFailure)]
    [InlineData(HttpStatusCode.ServiceUnavailable, EmailFailureKind.Transient)]
    [InlineData(HttpStatusCode.BadRequest, EmailFailureKind.MessageRejected)]
    [InlineData(HttpStatusCode.Conflict, EmailFailureKind.MessageRejected)]
    [InlineData(HttpStatusCode.UnprocessableEntity, EmailFailureKind.MessageRejected)]
    [InlineData(HttpStatusCode.BadGateway, EmailFailureKind.Unknown)]
    public async Task should_fall_back_to_http_status_classification_for_unknown_error_name(
        HttpStatusCode statusCode,
        EmailFailureKind expected
    )
    {
        var handler = new StubHttpMessageHandler(
            (_, _) =>
                Task.FromResult(
                    _JsonResponse(
                        statusCode,
                        $$"""{"statusCode":{{(int)statusCode}},"name":"future_unknown_code","message":"failed"}"""
                    )
                )
        );

        var response = await _CreateSender(handler).SendAsync(_Request(), AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(expected);
    }

    [Fact]
    public async Task should_preserve_base_url_sub_path_when_building_endpoint_uri()
    {
        Uri? capturedUri = null;
        var handler = new StubHttpMessageHandler(
            (req, _) =>
            {
                capturedUri = req.RequestUri;

                return Task.FromResult(_JsonResponse(HttpStatusCode.OK, """{"id":"msg-sub"}"""));
            }
        );

        var sender = _CreateSender(handler, baseUrl: "https://proxy.example.com/resend");
        var response = await sender.SendAsync(_Request(), AbortToken);

        response.Success.Should().BeTrue();
        capturedUri.Should().Be(new Uri("https://proxy.example.com/resend/emails"));
    }

    [Fact]
    public async Task should_reject_batch_when_derived_chunk_idempotency_key_exceeds_256_chars()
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

        // 255 chars + ":1" (2 chars) = 257 > 256
        var batch = new SendBatchEmailRequest
        {
            Emails = Enumerable.Range(0, 105).Select(i => _Request($"u{i}@example.com")).ToList(),
            IdempotencyKey = new string('k', 255),
        };

        var response = await sender.SendBatchAsync(batch, AbortToken);

        calls.Should().Be(0);
        response.FailureCount.Should().Be(105);
        response.Results.Should().AllSatisfy(r => r.FailureKind.Should().Be(EmailFailureKind.MessageRejected));
    }

    [Fact]
    public async Task should_continue_to_next_chunk_after_transport_failure_on_first_chunk()
    {
        var calls = 0;
        var handler = new StubHttpMessageHandler(
            (_, _) =>
            {
                calls++;
                if (calls == 1)
                {
                    return Task.FromException<HttpResponseMessage>(
                        new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused")
                    );
                }

                var ids = string.Join(',', Enumerable.Range(0, 5).Select(i => $$"""{"id":"ok-{{i}}"}"""));

                return Task.FromResult(_JsonResponse(HttpStatusCode.OK, $$"""{"data":[{{ids}}]}"""));
            }
        );
        var sender = _CreateSender(handler);

        var batch = new SendBatchEmailRequest
        {
            Emails = Enumerable.Range(0, 105).Select(i => _Request($"u{i}@example.com")).ToList(),
        };

        var response = await sender.SendBatchAsync(batch, AbortToken);

        calls.Should().Be(2);
        response.SuccessCount.Should().Be(5);
        response.FailureCount.Should().Be(100);
        response.Results[0].FailureKind.Should().Be(EmailFailureKind.Transient);
        response.Results[100].Success.Should().BeTrue();
        response.Results[100].ProviderMessageId.Should().Be("ok-0");
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("null")]
    [InlineData("""{"data":[{"id":"id-0"}],"errors":[{"index":1,"message":""}]}""")]
    public async Task should_handle_malformed_null_or_short_batch_responses_gracefully(string json)
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(_JsonResponse(HttpStatusCode.OK, json)));
        var sender = _CreateSender(handler);

        var batch = new SendBatchEmailRequest
        {
            Emails = [_Request("a@example.com"), _Request("b@example.com"), _Request("c@example.com")],
        };

        var response = await sender.SendBatchAsync(batch, AbortToken);

        response.Results.Should().HaveCount(3);
        response.AllSucceeded.Should().BeFalse();

        if (json.Contains("id-0", StringComparison.Ordinal))
        {
            response.Results[0].Success.Should().BeTrue();
            response.Results[1].FailureKind.Should().Be(EmailFailureKind.MessageRejected);
            response.Results[2].FailureKind.Should().Be(EmailFailureKind.Unknown);
        }
        else
        {
            response.Results.Should().AllSatisfy(r => r.FailureKind.Should().Be(EmailFailureKind.Unknown));
        }
    }

    [Fact]
    public async Task should_advance_data_cursor_past_blank_id_and_fail_chunk_on_invalid_error_indices()
    {
        // A blank data[0].id must fail only email 0 and still assign id-1 and id-2 to emails 1 and 2.
        var blankHandler = new StubHttpMessageHandler(
            (_, _) =>
                Task.FromResult(
                    _JsonResponse(HttpStatusCode.OK, """{"data":[{"id":""},{"id":"id-1"},{"id":"id-2"}]}""")
                )
        );
        var blankSender = _CreateSender(blankHandler);
        var batch = new SendBatchEmailRequest
        {
            Emails = [_Request("a@example.com"), _Request("b@example.com"), _Request("c@example.com")],
        };

        var blankResponse = await blankSender.SendBatchAsync(batch, AbortToken);

        blankResponse.Results[0].Success.Should().BeFalse();
        blankResponse.Results[0].FailureKind.Should().Be(EmailFailureKind.Unknown);
        blankResponse.Results[1].Success.Should().BeTrue();
        blankResponse.Results[1].ProviderMessageId.Should().Be("id-1");
        blankResponse.Results[2].Success.Should().BeTrue();
        blankResponse.Results[2].ProviderMessageId.Should().Be("id-2");

        // An error entry with an omitted or out-of-range index must fail the whole chunk as Unknown
        // rather than misattributing ProviderMessageId to the wrong email.
        string[] malformedPayloads =
        [
            """{"data":[{"id":"id-1"}],"errors":[{"message":"missing index"}]}""",
            """{"data":[{"id":"id-1"}],"errors":[{"index":99,"message":"out of range"}]}""",
            """{"data":[{"id":"id-1"}],"errors":[{"index":0,"message":"first"},{"index":0,"message":"dup"}]}""",
            """{"data":[{"id":"id-1"},{"id":"id-2"}],"errors":[{"index":0,"message":"overflow"}]}""",
        ];

        foreach (var payload in malformedPayloads)
        {
            var handler = new StubHttpMessageHandler(
                (_, _) => Task.FromResult(_JsonResponse(HttpStatusCode.OK, payload))
            );
            var sender = _CreateSender(handler);
            var res = await sender.SendBatchAsync(
                new SendBatchEmailRequest { Emails = [_Request("a@example.com"), _Request("b@example.com")] },
                AbortToken
            );

            res.Results.Should().HaveCount(2);
            res.Results.Should()
                .AllSatisfy(r =>
                {
                    r.Success.Should().BeFalse();
                    r.FailureKind.Should().Be(EmailFailureKind.Unknown);
                });
        }
    }

    [Fact]
    public async Task should_propagate_caller_cancellation_during_batch_send()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHttpMessageHandler(
            (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();

                return Task.FromResult(_JsonResponse(HttpStatusCode.OK, """{"data":[]}"""));
            }
        );
        var sender = _CreateSender(handler);

        var act = async () =>
            await sender.SendBatchAsync(new SendBatchEmailRequest { Emails = [_Request()] }, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static ResendEmailSender _CreateSender(
        HttpMessageHandler handler,
        string baseUrl = "https://api.resend.com",
        TimeProvider? timeProvider = null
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
            NullLogger<ResendEmailSender>.Instance,
            timeProvider
        );
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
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
