// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using Headless.Emails;
using Headless.Emails.Aws;
using Headless.Emails.Dev;
using Headless.Emails.Mailkit;
using Headless.Testing.Tests;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Options;
using MimeKit;
using SmtpClient = MailKit.Net.Smtp.SmtpClient;

namespace Tests;

public sealed class EmailEnhancementsConformanceTests : TestBase
{
    [Fact]
    public void should_validate_single_email_request_headers_tags_idempotency_key_and_content_id()
    {
        var valid = _RichRequest();

        valid.Invoking(static r => r.Validate()).Should().NotThrow();

        (_RichRequest() with { Headers = new Dictionary<string, string>(StringComparer.Ordinal) { [""] = "v" } })
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        (
            _RichRequest() with
            {
                Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Bad:Key"] = "v" },
            }
        )
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        (
            _RichRequest() with
            {
                Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Bad"] = "line1\r\nline2" },
            }
        )
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        (
            _RichRequest() with
            {
                Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Blank"] = "  " },
            }
        )
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        (_RichRequest() with { Tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["bad\nkey"] = "v" } })
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        (_RichRequest() with { Tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["k"] = "" } })
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        (_RichRequest() with { IdempotencyKey = "   " })
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        (_RichRequest() with { IdempotencyKey = "key\r\ninject" })
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        (
            _RichRequest() with
            {
                Attachments =
                [
                    new EmailRequestAttachment
                    {
                        Name = "a.png",
                        File = new byte[] { 1 },
                        ContentId = "<>",
                    },
                ],
            }
        )
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        (
            _RichRequest() with
            {
                Attachments =
                [
                    new EmailRequestAttachment
                    {
                        Name = "a.png",
                        File = new byte[] { 1 },
                        ContentId = "cid\nbad",
                    },
                ],
            }
        )
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();
    }

    [Fact]
    public void should_validate_batch_request_and_response_contracts()
    {
        var emptyBatch = new SendBatchEmailRequest { Emails = [] };
        emptyBatch.Invoking(static r => r.Validate()).Should().Throw<ArgumentException>();

        var badMode = new SendBatchEmailRequest
        {
            Emails = [_RichRequest()],
            ValidationMode = (EmailBatchValidationMode)99,
        };
        badMode.Invoking(static r => r.Validate()).Should().Throw<ArgumentException>();

        var badKey = new SendBatchEmailRequest { Emails = [_RichRequest()], IdempotencyKey = " " };
        badKey.Invoking(static r => r.Validate()).Should().Throw<ArgumentException>();

        var mixed = SendBatchEmailResponse.FromResults([
            SendSingleEmailResponse.Succeeded("id-1"),
            SendSingleEmailResponse.Failed("bad", EmailFailureKind.MessageRejected),
        ]);
        mixed.AllSucceeded.Should().BeFalse();
        mixed.AnySucceeded.Should().BeTrue();
        mixed.SuccessCount.Should().Be(1);
        mixed.FailureCount.Should().Be(1);

        var aggregate = SendBatchEmailResponse.FromAggregate(3, SendSingleEmailResponse.Succeeded("ok"));
        aggregate.AllSucceeded.Should().BeTrue();
        aggregate.AnySucceeded.Should().BeTrue();
        aggregate.SuccessCount.Should().Be(3);
        aggregate.FailureCount.Should().Be(0);
        aggregate.Results.Should().HaveCount(3);
    }

    [Fact]
    public async Task should_map_reply_to_headers_and_inline_cid_attachments_to_mime_message()
    {
        var request = _RichRequest();

        using var message = await request.ConvertToMimeMessageAsync(AbortToken);

        message
            .ReplyTo.Mailboxes.Should()
            .ContainSingle(static m => m.Address == "reply@example.com" && m.Name == "Support");
        message.Headers["List-Unsubscribe"].Should().Be("<mailto:unsub@example.com>");
        message.Headers["X-Custom-Ref"].Should().Be("ref-1");

        // Inline CID attachment becomes a LinkedResource inside multipart/related when HTML body is set.
        var bodyParts = message.BodyParts.OfType<MimePart>().ToList();
        var inlinePart = bodyParts.Single(static p => string.Equals(p.ContentId, "logo", StringComparison.Ordinal));
        inlinePart.ContentDisposition!.Disposition.Should().Be(ContentDisposition.Inline);
        inlinePart.ContentType.MimeType.Should().Be("image/png");

        // Regular attachment remains a standard attachment part.
        var regularPart = message
            .Attachments.OfType<MimePart>()
            .Single(static p => string.Equals(p.FileName, "invoice.pdf", StringComparison.Ordinal));
        regularPart.ContentId.Should().BeNull();
        regularPart.ContentDisposition!.Disposition.Should().Be(ContentDisposition.Attachment);
    }

    [Fact]
    public async Task should_preserve_inline_cid_attachment_when_email_has_only_text_body()
    {
        var request = new SendSingleEmailRequest
        {
            From = "from@example.com",
            Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress("to@example.com")] },
            Subject = "Text only with CID",
            MessageText = "Plain body",
            Attachments =
            [
                new EmailRequestAttachment
                {
                    Name = "logo.png",
                    File = new byte[] { 1, 2, 3 },
                    ContentType = "image/png",
                    ContentId = "logo",
                },
            ],
        };

        using var message = await request.ConvertToMimeMessageAsync(AbortToken);

        var inlinePart = message
            .BodyParts.OfType<MimePart>()
            .Single(static p => string.Equals(p.ContentId, "logo", StringComparison.Ordinal));
        inlinePart.ContentDisposition!.Disposition.Should().Be(ContentDisposition.Inline);
    }

    [Fact]
    public async Task should_map_reply_to_headers_tags_and_ignore_idempotency_key_on_aws_ses_simple_path()
    {
        var ses = Substitute.For<IAmazonSimpleEmailServiceV2>();
        SendEmailRequest? captured = null;
        ses.SendEmailAsync(Arg.Do<SendEmailRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new SendEmailResponse { HttpStatusCode = HttpStatusCode.OK, MessageId = "ses-1" });

        var sender = new AwsSesEmailSender(ses, NullLogger<AwsSesEmailSender>.Instance);
        var request = _RichRequest() with { Attachments = [] };

        var result = await sender.SendAsync(request, AbortToken);

        result.Success.Should().BeTrue();
        captured!.Content.Simple.Should().NotBeNull();
        captured.Content.Raw.Should().BeNull();
        captured.ReplyToAddresses.Should().ContainSingle(static a => a.Contains("reply@example.com"));
        captured.EmailTags.Should().Contain(static t => t.Name == "category" && t.Value == "billing");
        captured
            .Content.Simple.Headers.Should()
            .Contain(static h => h.Name == "List-Unsubscribe" && h.Value == "<mailto:unsub@example.com>");
    }

    [Fact]
    public async Task should_use_raw_mime_with_tags_when_aws_ses_has_inline_cid_or_more_than_15_headers()
    {
        var ses = Substitute.For<IAmazonSimpleEmailServiceV2>();
        SendEmailRequest? captured = null;
        byte[]? rawBytes = null;
        ses.SendEmailAsync(
                Arg.Do<SendEmailRequest>(r =>
                {
                    captured = r;
                    rawBytes = r.Content.Raw?.Data?.ToArray();
                }),
                Arg.Any<CancellationToken>()
            )
            .Returns(new SendEmailResponse { HttpStatusCode = HttpStatusCode.OK, MessageId = "ses-raw" });

        var sender = new AwsSesEmailSender(ses, NullLogger<AwsSesEmailSender>.Instance);

        // Case 1: inline CID attachment + tags + headers -> Raw MIME with EmailTags
        var inlineResult = await sender.SendAsync(_RichRequest(), AbortToken);
        inlineResult.Success.Should().BeTrue();
        captured!.Content.Raw.Should().NotBeNull();
        captured.EmailTags.Should().Contain(static t => t.Name == "category" && t.Value == "billing");
        var rawText = Encoding.UTF8.GetString(rawBytes!);
        rawText.Should().Contain("Reply-To:");
        rawText.Should().Contain("List-Unsubscribe:");
        rawText.Should().Contain("Content-Id: <logo>");

        // Case 2: > 15 headers without attachments -> Raw MIME fallback
        var manyHeaders = Enumerable.Range(1, 16).ToDictionary(i => $"X-H-{i}", i => $"v-{i}", StringComparer.Ordinal);
        var headerOverflowRequest = _RichRequest() with { Attachments = [], Headers = manyHeaders };
        var overflowResult = await sender.SendAsync(headerOverflowRequest, AbortToken);
        overflowResult.Success.Should().BeTrue();
        captured.Content.Raw.Should().NotBeNull();
        captured.Content.Simple.Should().BeNull();
        Encoding.UTF8.GetString(rawBytes!).Should().Contain("X-H-16: v-16");
    }

    [Fact]
    public async Task should_reuse_one_pooled_connection_for_mailkit_batch_and_recover_on_mid_batch_drop()
    {
        await using var server = new LoopbackSmtpServer();
        var options = new MailkitSmtpOptions
        {
            Server = "127.0.0.1",
            Port = server.Port,
            SocketOptions = SecureSocketOptions.None,
            Timeout = TimeSpan.FromSeconds(5),
        };
        var monitor = Substitute.For<IOptionsMonitor<MailkitSmtpOptions>>();
        monitor.Get(Arg.Any<string?>()).Returns(options);

        var pool = new DefaultObjectPoolProvider { MaximumRetained = 2 }.Create(
            new SmtpClientPooledObjectPolicy(monitor, optionsName: null)
        );
        var sender = new MailkitEmailSender(pool, monitor, optionsName: null, NullLogger<MailkitEmailSender>.Instance);

        // Happy batch of 3 rich emails (with ReplyTo, Headers, inline CID, ignored Tags & IdempotencyKey) -> 1 connection!
        var batch = new SendBatchEmailRequest
        {
            Emails = [_RichRequest(), _RichRequest(), _RichRequest()],
            IdempotencyKey = "ignored-on-smtp",
        };

        var result = await sender.SendBatchAsync(batch, AbortToken);

        result.AllSucceeded.Should().BeTrue();
        result.SuccessCount.Should().Be(3);
        server.Connections.Should().Be(1);
        server.MessagesQueued.Should().Be(3);

        // Drop transaction 5 (2nd item of next batch) on DATA -> item fails, item 3 reconnects and succeeds!
        server.DropTransaction(5, SmtpDropPoint.OnData);
        var partialResult = await sender.SendBatchAsync(batch, AbortToken);

        partialResult.Results.Should().HaveCount(3);
        partialResult.Results[0].Success.Should().BeTrue();
        partialResult.Results[1].Success.Should().BeFalse();
        partialResult.Results[2].Success.Should().BeTrue();
        partialResult.SuccessCount.Should().Be(2);
        partialResult.FailureCount.Should().Be(1);
    }

    [Fact]
    public async Task should_capture_and_export_all_new_fields_and_batches_in_dev_and_noop_senders()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"headless-email-test-{Guid.NewGuid():N}.txt");
        try
        {
            var store = new EmailCaptureStore(capacity: 20, TimeProvider.System);
            using var devSender = new DevEmailSender(
                new DevEmailOptions { FilePath = tempFile, MaxCapturedAttachmentBytes = 1024 },
                store,
                senderName: "dev-main"
            );

            var headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["List-Unsubscribe"] = "<mailto:unsub@example.com>",
            };
            var tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["category"] = "welcome" };

            var request = _RichRequest() with { Headers = headers, Tags = tags };

            var batchResponse = await devSender.SendBatchAsync(
                new SendBatchEmailRequest { Emails = [request, _RichRequest()], IdempotencyKey = "batch-dev-1" },
                AbortToken
            );

            // Mutate caller dictionaries after send to prove snapshot isolation.
            headers["List-Unsubscribe"] = "mutated";
            tags["category"] = "mutated";

            batchResponse.AllSucceeded.Should().BeTrue();
            batchResponse.SuccessCount.Should().Be(2);

            var captured = store.Query(new EmailCaptureQuery { Search = "reply@example.com" });
            captured.Should().HaveCount(2);

            var first = captured[^1];
            first.ReplyTo.Should().ContainSingle(static a => a.EmailAddress == "reply@example.com");
            first.Headers["List-Unsubscribe"].Should().Be("<mailto:unsub@example.com>");
            first.Tags["category"].Should().Be("welcome");
            first.IdempotencyKey.Should().Be("idem-key-1");
            first.Attachments.Should().Contain(static a => a.FileName == "logo.png" && a.ContentId == "logo");

            // Export .eml and verify MIME + X-Headless-* headers
            await using var emlStream = new MemoryStream();
            await first.WriteEmlAsync(emlStream, AbortToken);
            var eml = Encoding.UTF8.GetString(emlStream.ToArray());
            eml.Should().Contain("Reply-To:");
            eml.Should().Contain("List-Unsubscribe: <mailto:unsub@example.com>");
            eml.Should().Contain("X-Headless-Idempotency-Key: idem-key-1");
            eml.Should().Contain("X-Headless-Tag: category=welcome");
            eml.Should().Contain("Content-Id: <logo>");

            // Verify file copy includes new fields
            var fileContent = await File.ReadAllTextAsync(tempFile, AbortToken);
            fileContent.Should().Contain("Reply-To:");
            fileContent.Should().Contain("Idempotency-Key: idem-key-1");
            fileContent.Should().Contain("List-Unsubscribe: <mailto:unsub@example.com>");
            fileContent.Should().Contain("category=welcome");
            fileContent.Should().Contain("(cid:logo)");

            // Noop batch sender discards cleanly and returns matching count
            var noop = new NoopEmailSender();
            var noopBatch = await noop.SendBatchAsync(
                new SendBatchEmailRequest { Emails = [request, request] },
                AbortToken
            );
            noopBatch.AllSucceeded.Should().BeTrue();
            noopBatch.SuccessCount.Should().Be(2);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void should_cover_retry_after_and_additional_request_validation_edge_cases()
    {
        var failed = SendSingleEmailResponse.Failed(
            "rate limited",
            EmailFailureKind.RateLimited,
            TimeSpan.FromSeconds(12)
        );
        failed.RetryAfter.Should().Be(TimeSpan.FromSeconds(12));

        var negativeAct = () =>
            SendSingleEmailResponse.Failed("rate limited", EmailFailureKind.RateLimited, TimeSpan.FromSeconds(-1));
        negativeAct.Should().Throw<ArgumentOutOfRangeException>();

        (_RichRequest() with { Tags = new Dictionary<string, string>(StringComparer.Ordinal) { [""] = "v" } })
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        (_RichRequest() with { Attachments = [null!] })
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentNullException>();

        (
            _RichRequest() with
            {
                Attachments =
                [
                    new EmailRequestAttachment
                    {
                        Name = "a.png",
                        File = new byte[] { 1 },
                        ContentId = "   ",
                    },
                ],
            }
        )
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentException>();

        new SendBatchEmailRequest { Emails = null! }
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentNullException>();

        new SendBatchEmailRequest { Emails = [_RichRequest(), null!] }
            .Invoking(static r => r.Validate())
            .Should()
            .Throw<ArgumentNullException>();

        var now = new DateTimeOffset(2026, 12, 21, 16, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        EmailRetryAfterParser.ParseHeaderValue(null, clock).Should().BeNull();
        EmailRetryAfterParser.ParseHeaderValue("invalid", clock).Should().BeNull();
        EmailRetryAfterParser.ParseHeaderValue("2026-12-21T16:01:00Z", clock).Should().Be(TimeSpan.FromSeconds(60));
        EmailRetryAfterParser.ParseHeaderValue("2026-12-21T15:59:00Z", clock).Should().Be(TimeSpan.Zero);
        EmailRetryAfterParser.ParseSeconds("invalid").Should().BeNull();
        EmailRetryAfterParser.ParseMilliseconds("invalid").Should().BeNull();
        EmailRetryAfterParser.Parse(null, clock).Should().BeNull();
    }

    [Fact]
    public void should_return_null_instead_of_overflowing_for_huge_retry_after_values()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 21, 16, 0, 0, TimeSpan.Zero));

        EmailRetryAfterParser.ParseHeaderValue("999999999999", clock).Should().BeNull();
        EmailRetryAfterParser.ParseSeconds("999999999999").Should().BeNull();
        EmailRetryAfterParser.ParseMilliseconds("1000000000000000").Should().BeNull();
    }

    [Theory]
    [InlineData("X Custom")]
    [InlineData("X\tCustom")]
    [InlineData("X-Ümlaut")]
    [InlineData("X\u007FControl")]
    public void should_reject_non_rfc5322_header_names_in_request_validation(string badHeaderName)
    {
        var request = _RichRequest() with
        {
            Headers = new Dictionary<string, string>(StringComparer.Ordinal) { [badHeaderName] = "1" },
        };

        request.Invoking(static r => r.Validate()).Should().Throw<ArgumentException>();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Fact]
    public async Task should_short_circuit_mailkit_batch_on_auth_failure_and_propagate_cancellation()
    {
        using var authClient = new FakeAuthFailingSmtpClient();

        var options = new MailkitSmtpOptions
        {
            Server = "smtp.example.com",
            Port = 587,
            User = "user",
            Password = "bad",
            SocketOptions = SecureSocketOptions.None,
        };
        var monitor = Substitute.For<IOptionsMonitor<MailkitSmtpOptions>>();
        monitor.Get(Arg.Any<string?>()).Returns(options);

        var pool = Substitute.For<ObjectPool<SmtpClient>>();
        pool.Get().Returns(authClient);

        var sender = new MailkitEmailSender(pool, monitor, optionsName: null, NullLogger<MailkitEmailSender>.Instance);
        var batch = new SendBatchEmailRequest { Emails = [_RichRequest(), _RichRequest(), _RichRequest()] };

        var response = await sender.SendBatchAsync(batch, AbortToken);

        response.FailureCount.Should().Be(3);
        response.Results.Should().AllSatisfy(r => r.FailureKind.Should().Be(EmailFailureKind.AuthFailure));
        pool.Received(1).Get();

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var cancelAct = async () => await sender.SendBatchAsync(batch, cts.Token);
        await cancelAct.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class FakeAuthFailingSmtpClient : SmtpClient
    {
        public override Task ConnectAsync(
            string host,
            int port = 0,
            SecureSocketOptions options = SecureSocketOptions.Auto,
            CancellationToken cancellationToken = default
        )
        {
            return Task.CompletedTask;
        }

        public override Task AuthenticateAsync(
            Encoding encoding,
            ICredentials credentials,
            CancellationToken cancellationToken = default
        )
        {
            return Task.FromException(new AuthenticationException("535 Authentication failed"));
        }
    }

    private static SendSingleEmailRequest _RichRequest()
    {
        return new SendSingleEmailRequest
        {
            From = new EmailRequestAddress("from@example.com", "Acme"),
            Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress("to@example.com")] },
            ReplyTo = [new EmailRequestAddress("reply@example.com", "Support")],
            Subject = "Hello",
            MessageHtml = "<p>Hi <img src=\"cid:logo\" /></p>",
            MessageText = "Hi",
            Headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["List-Unsubscribe"] = "<mailto:unsub@example.com>",
                ["X-Custom-Ref"] = "ref-1",
            },
            Tags = new Dictionary<string, string>(StringComparer.Ordinal) { ["category"] = "billing" },
            IdempotencyKey = "idem-key-1",
            Attachments =
            [
                new EmailRequestAttachment
                {
                    Name = "logo.png",
                    File = new byte[] { 1, 2, 3, 4 },
                    ContentType = "image/png",
                    ContentId = "<logo>",
                },
                new EmailRequestAttachment { Name = "invoice.pdf", File = "pdf"u8.ToArray() },
            ],
        };
    }
}
