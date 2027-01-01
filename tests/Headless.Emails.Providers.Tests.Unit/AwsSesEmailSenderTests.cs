// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using Headless.Emails;
using Headless.Emails.Aws;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed class AwsSesEmailSenderTests : TestBase
{
    private const string _MessageId = "ses-message-id-1";
    private readonly IAmazonSimpleEmailServiceV2 _ses = Substitute.For<IAmazonSimpleEmailServiceV2>();
    private readonly AwsSesEmailSender _sender;

    public AwsSesEmailSenderTests()
    {
        _sender = new AwsSesEmailSender(_ses, NullLogger<AwsSesEmailSender>.Instance);
    }

    [Fact]
    public async Task should_use_the_simple_content_path_when_no_attachments()
    {
        var captured = _CaptureRequest(HttpStatusCode.OK);

        var result = await _sender.SendAsync(_Request(), AbortToken);

        result.Success.Should().BeTrue();
        result.ProviderMessageId.Should().Be(_MessageId);
        captured().Content.Simple.Should().NotBeNull();
        captured().Content.Raw.Should().BeNull();
    }

    [Fact]
    public async Task should_use_the_raw_content_path_when_attachments()
    {
        var captured = _CaptureRequest(HttpStatusCode.OK);

        var request = _Request() with
        {
            Attachments = [new EmailRequestAttachment { Name = "a.txt", File = new byte[] { 1, 2, 3 } }],
        };

        var result = await _sender.SendAsync(request, AbortToken);

        result.Success.Should().BeTrue();
        captured().Content.Raw.Should().NotBeNull();
        captured().Content.Simple.Should().BeNull();
    }

    [Theory]
    [InlineData(false, "transactional")]
    [InlineData(false, null)]
    [InlineData(true, "transactional")]
    [InlineData(true, null)]
    public async Task should_send_the_configuration_set_name_when_named_and_none_otherwise(
        bool withAttachment,
        string? configurationSetName
    )
    {
        var captured = _CaptureRequest(HttpStatusCode.OK);
        var sender = new AwsSesEmailSender(_ses, NullLogger<AwsSesEmailSender>.Instance, configurationSetName);

        var request = _Request() with
        {
            Attachments = withAttachment
                ? [new EmailRequestAttachment { Name = "a.txt", File = new byte[] { 1, 2, 3 } }]
                : [],
        };

        _ = await sender.SendAsync(request, AbortToken);

        (captured().Content.Raw is not null).Should().Be(withAttachment);
        captured().ConfigurationSetName.Should().Be(configurationSetName);
    }

    [Fact]
    public async Task should_carry_bcc_on_the_envelope_and_hide_it_from_the_mime_when_raw_path()
    {
        byte[]? rawBytes = null;
        SendEmailRequest? captured = null;
        _ses.SendEmailAsync(
                Arg.Do<SendEmailRequest>(r =>
                {
                    captured = r;
                    if (r.Content.Raw?.Data is { } ms)
                    {
                        rawBytes = ms.ToArray();
                    }
                }),
                Arg.Any<CancellationToken>()
            )
            .Returns(new SendEmailResponse { HttpStatusCode = HttpStatusCode.OK });

        var request = _Request() with
        {
            Destination = new EmailRequestDestination
            {
                ToAddresses = [new EmailRequestAddress("to@example.com")],
                BccAddresses = [new EmailRequestAddress("secret@example.com")],
            },
            Attachments = [new EmailRequestAttachment { Name = "a.txt", File = new byte[] { 1, 2, 3 } }],
        };

        var result = await _sender.SendAsync(request, AbortToken);

        result.Success.Should().BeTrue();
        captured!.Destination.BccAddresses.Should().ContainSingle(a => a.Contains("secret@example.com"));
        Encoding.UTF8.GetString(rawBytes!).Should().NotContain("secret@example.com");
    }

    [Fact]
    public async Task should_return_failed_when_non_success_status()
    {
        _CaptureRequest(HttpStatusCode.ServiceUnavailable);

        var result = await _sender.SendAsync(_Request(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureError.Should().NotBeNull();
    }

    [Fact]
    public async Task should_return_failed_and_surface_the_provider_message_when_ses_typed_exception()
    {
        _ses.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromException<SendEmailResponse>(new MessageRejectedException("Email address is not verified"))
            );

        var result = await _sender.SendAsync(_Request(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureError.Should().Be("Email address is not verified");
        result.ProviderMessageId.Should().BeNull();
    }

    [Fact]
    public async Task should_return_failed_when_transport_exception()
    {
        _ses.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SendEmailResponse>(new HttpRequestException("connection reset")));

        var result = await _sender.SendAsync(_Request(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureError.Should().Be("connection reset");
    }

    [Fact]
    public async Task should_propagate_when_operation_canceled()
    {
        // Only the CALLER's own cancellation propagates. The sender rethrows under
        // `when (cancellationToken.IsCancellationRequested)`, so the caller's token must actually be cancelled --
        // asserting the throw while passing an uncancelled token tests the other branch by accident.
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        _ses.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SendEmailResponse>(new OperationCanceledException()));

        var act = async () => await _sender.SendAsync(_Request(), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_return_failed_when_provider_side_cancellation_the_caller_did_not_cancel()
    {
        // The other side of that guard, previously untested: an AWS SDK internal timeout surfaces as a
        // TaskCanceledException while the caller's token is untouched. That is a delivery failure, not a
        // cancellation, so it must become a failed response rather than propagate.
        _ses.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<SendEmailResponse>(new TaskCanceledException("SDK timeout")));

        var result = await _sender.SendAsync(_Request(), AbortToken);

        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task should_throw_before_calling_ses_when_missing_body()
    {
        var request = _Request() with { MessageText = null, MessageHtml = null };

        var act = async () => await _sender.SendAsync(request, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await _ses.DidNotReceive().SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_quote_a_display_name_with_specials_when_simple_path()
    {
        var captured = _CaptureRequest(HttpStatusCode.OK);

        var request = _Request() with
        {
            From = new EmailRequestAddress("from@example.com", "Acme, Inc."),
            Destination = new EmailRequestDestination
            {
                ToAddresses = [new EmailRequestAddress("to@example.com", "Smith, John")],
                CcAddresses = [new EmailRequestAddress("cc@example.com", "a <b>")],
                BccAddresses = [new EmailRequestAddress("bcc@example.com")],
            },
        };

        var result = await _sender.SendAsync(request, AbortToken);

        result.Success.Should().BeTrue();
        captured().FromEmailAddress.Should().Be("\"Acme, Inc.\" <from@example.com>");
        captured().Destination.ToAddresses.Should().Equal("\"Smith, John\" <to@example.com>");
        captured().Destination.CcAddresses.Should().Equal("\"a <b>\" <cc@example.com>");
        captured().Destination.BccAddresses.Should().Equal("bcc@example.com");
    }

    [Fact]
    public async Task should_encode_a_non_ascii_display_name_on_one_line_when_raw_path()
    {
        var captured = _CaptureRequest(HttpStatusCode.OK);
        // Long enough that default 78-column folding would insert a CRLF into the envelope string.
        var displayName = string.Concat(Enumerable.Repeat("متجر أكمي ", 8)).TrimEnd();

        var request = _Request() with
        {
            From = new EmailRequestAddress("from@example.com", displayName),
            Destination = new EmailRequestDestination
            {
                ToAddresses = [new EmailRequestAddress("to@example.com", displayName)],
            },
            Attachments = [new EmailRequestAttachment { Name = "a.txt", File = new byte[] { 1, 2, 3 } }],
        };

        var result = await _sender.SendAsync(request, AbortToken);

        result.Success.Should().BeTrue();

        foreach (var address in (string[])[captured().FromEmailAddress, .. captured().Destination.ToAddresses])
        {
            address.Should().StartWith("=?utf-8?").And.NotContain("\r").And.NotContain("\n");
            address.Should().MatchRegex(@"^[\x20-\x7E]+$", "SES requires a 7-bit envelope address");
            MimeKit.MailboxAddress.Parse(address).Name.Should().Be(displayName);
        }
    }

    [Fact]
    public async Task should_classify_ses_exceptions_status_codes_and_transport_faults()
    {
        var cases = new (Exception Exception, EmailFailureKind Expected)[]
        {
            (new Amazon.SimpleEmailV2.Model.TooManyRequestsException("slow down"), EmailFailureKind.RateLimited),
            (new LimitExceededException("daily quota"), EmailFailureKind.QuotaExceeded),
            (new AccountSuspendedException("suspended"), EmailFailureKind.QuotaExceeded),
            (new SendingPausedException("paused"), EmailFailureKind.QuotaExceeded),
            (new MessageRejectedException("rejected"), EmailFailureKind.MessageRejected),
            (new MailFromDomainNotVerifiedException("unverified"), EmailFailureKind.MessageRejected),
            (new BadRequestException("bad"), EmailFailureKind.MessageRejected),
            (new NotFoundException("missing"), EmailFailureKind.MessageRejected),
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "throttled",
                    ErrorType.Receiver,
                    "Throttling",
                    "req-1",
                    HttpStatusCode.BadRequest
                ),
                EmailFailureKind.RateLimited
            ),
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "denied",
                    ErrorType.Sender,
                    "AccessDenied",
                    "req-2",
                    HttpStatusCode.Forbidden
                ),
                EmailFailureKind.AuthFailure
            ),
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "quota",
                    ErrorType.Sender,
                    "LimitExceededException",
                    "req-3",
                    HttpStatusCode.BadRequest
                ),
                EmailFailureKind.QuotaExceeded
            ),
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "rejected",
                    ErrorType.Sender,
                    "MessageRejected",
                    "req-4",
                    HttpStatusCode.BadRequest
                ),
                EmailFailureKind.MessageRejected
            ),
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "unauth",
                    ErrorType.Sender,
                    "Other",
                    "req-5",
                    HttpStatusCode.Unauthorized
                ),
                EmailFailureKind.AuthFailure
            ),
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "unavailable",
                    ErrorType.Receiver,
                    "Other",
                    "req-6",
                    HttpStatusCode.ServiceUnavailable
                ),
                EmailFailureKind.Transient
            ),
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "rate",
                    ErrorType.Receiver,
                    "Other",
                    "req-7",
                    HttpStatusCode.TooManyRequests
                ),
                EmailFailureKind.RateLimited
            ),
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "other",
                    ErrorType.Receiver,
                    "Other",
                    "req-8",
                    HttpStatusCode.InternalServerError
                ),
                EmailFailureKind.Unknown
            ),
            (new SocketException((int)SocketError.ConnectionRefused), EmailFailureKind.Transient),
            (new IOException("reset"), EmailFailureKind.Unknown),
        };

        foreach (var (exception, expected) in cases)
        {
            _ses.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
                .Returns<SendEmailResponse>(_ => throw exception);

            var result = await _sender.SendAsync(_Request(), AbortToken);

            result.Success.Should().BeFalse();
            result.FailureKind.Should().Be(expected, $"for {exception.GetType().Name} ({exception.Message})");
            result.FailureCode.Should().Be((exception as AmazonSimpleEmailServiceV2Exception)?.ErrorCode);
        }

        // Non-2xx response status classification.
        _CaptureRequest(HttpStatusCode.ServiceUnavailable);
        (await _sender.SendAsync(_Request(), AbortToken)).FailureKind.Should().Be(EmailFailureKind.Transient);
    }

    [Fact]
    public async Task should_classify_generic_ses_400_and_404_rejections_as_message_rejected()
    {
        var cases = new (AmazonSimpleEmailServiceV2Exception Exception, EmailFailureKind Expected)[]
        {
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "invalid param",
                    ErrorType.Sender,
                    "ValidationException",
                    "req-400",
                    HttpStatusCode.BadRequest
                ),
                EmailFailureKind.MessageRejected
            ),
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "missing config set",
                    ErrorType.Sender,
                    "NotFoundException",
                    "req-404",
                    HttpStatusCode.NotFound
                ),
                EmailFailureKind.MessageRejected
            ),
            (
                new AmazonSimpleEmailServiceV2Exception(
                    "unprocessable",
                    ErrorType.Sender,
                    "Other",
                    "req-422",
                    HttpStatusCode.UnprocessableEntity
                ),
                EmailFailureKind.MessageRejected
            ),
        };

        foreach (var (exception, expected) in cases)
        {
            _ses.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
                .Returns<SendEmailResponse>(_ => throw exception);

            var result = await _sender.SendAsync(_Request(), AbortToken);

            result.Success.Should().BeFalse();
            result.FailureKind.Should().Be(expected);
        }

        _CaptureRequest(HttpStatusCode.BadRequest);
        (await _sender.SendAsync(_Request(), AbortToken)).FailureKind.Should().Be(EmailFailureKind.MessageRejected);

        _CaptureRequest(HttpStatusCode.NotFound);
        (await _sender.SendAsync(_Request(), AbortToken)).FailureKind.Should().Be(EmailFailureKind.MessageRejected);
    }

    private Func<SendEmailRequest> _CaptureRequest(HttpStatusCode status)
    {
        SendEmailRequest? captured = null;
        _ses.SendEmailAsync(Arg.Do<SendEmailRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new SendEmailResponse { HttpStatusCode = status, MessageId = _MessageId });
        return () => captured!;
    }

    private static SendSingleEmailRequest _Request()
    {
        return new()
        {
            From = "from@example.com",
            Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress("to@example.com")] },
            Subject = "subject",
            MessageText = "body",
        };
    }
}
