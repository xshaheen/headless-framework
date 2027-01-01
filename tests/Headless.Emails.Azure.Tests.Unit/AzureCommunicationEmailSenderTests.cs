// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Sockets;
using Azure;
using Azure.Communication.Email;
using Headless.Emails;
using Headless.Emails.Azure;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class AzureCommunicationEmailSenderTests : TestBase
{
    private const string _SenderAddress = "sender@example.com";
    private const string _RecipientAddress = "recipient@example.com";

    private readonly RecordingLoggerProvider _logs = new();
    private readonly ILogger<AzureCommunicationEmailSender> _logger;

    public AzureCommunicationEmailSenderTests()
    {
        _logger = _logs.CreateLogger<AzureCommunicationEmailSender>();
    }

    [Fact]
    public async Task should_return_succeeded_when_operation_completes_with_succeeded_status()
    {
        // given
        var operation = _OperationWith(EmailSendStatus.Succeeded);
        var sender = new AzureCommunicationEmailSender(new FakeEmailClient(_ => operation), _logger);

        // when
        var response = await sender.SendAsync(_Request(), AbortToken);

        // then
        response.Success.Should().BeTrue();
        response.ProviderMessageId.Should().Be("op-123");
        _logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task should_return_failed_with_the_terminal_status_when_operation_completes_with_non_success_status()
    {
        // given
        var operation = _OperationWith(EmailSendStatus.Failed, operationId: "op-failed");
        var sender = new AzureCommunicationEmailSender(new FakeEmailClient(_ => operation), _logger);

        // when
        var response = await sender.SendAsync(_Request(), AbortToken);

        // then - the response surfaces the terminal status (parity with the exception paths); the no-PII
        // invariant is asserted on the LOG path, not the response.
        response.Success.Should().BeFalse();
        response.FailureError.Should().Contain("Failed");
        _logs.Entries.Should().NotBeEmpty();
        _AssertLogsHaveNoAddress();
    }

    [Fact]
    public async Task should_return_failed_with_the_provider_detail_when_request_failed_exception_is_thrown()
    {
        // given
        var exception = new RequestFailedException(400, "Bad Request", "EmailRejected", innerException: null);
        var sender = new AzureCommunicationEmailSender(new FakeEmailClient(_ => throw exception), _logger);

        // when
        var response = await sender.SendAsync(_Request(), AbortToken);

        // then - the caller receives the provider's raw rejection reason (parity with SES/Mailkit); the
        // no-PII invariant is asserted on the LOG path, not the response.
        response.Success.Should().BeFalse();
        response.FailureError.Should().Be(exception.Message);
        _logs.Entries.Should().NotBeEmpty();
        _AssertLogsHaveNoAddress();
    }

    [Fact]
    public async Task should_return_failed_when_a_non_request_failed_transport_fault_is_thrown()
    {
        // given - a transport/SDK fault that is neither a RequestFailedException nor a caller cancellation.
        var exception = new HttpRequestException("connection reset");
        var sender = new AzureCommunicationEmailSender(new FakeEmailClient(_ => throw exception), _logger);

        // when
        var response = await sender.SendAsync(_Request(), AbortToken);

        // then - it is returned as a failed response rather than thrown; the log records only the type.
        response.Success.Should().BeFalse();
        response.FailureError.Should().Be(exception.Message);
        _logs.Entries.Should().NotBeEmpty();
        _AssertLogsHaveNoAddress();
    }

    [Fact]
    public async Task should_propagate_caller_cancellation()
    {
        // given - the caller's own token is cancelled and ACS surfaces an OperationCanceledException.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var sender = new AzureCommunicationEmailSender(
            new FakeEmailClient(_ => throw new OperationCanceledException(cts.Token)),
            _logger
        );

        // when
        var action = async () => await sender.SendAsync(_Request(), cts.Token);

        // then - only the caller's own cancellation propagates.
        await action.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_return_failed_when_operation_canceled_without_caller_cancellation()
    {
        // given - an OperationCanceledException raised while the caller's token is NOT cancelled.
        var sender = new AzureCommunicationEmailSender(
            new FakeEmailClient(_ => throw new OperationCanceledException()),
            _logger
        );

        // when
        var response = await sender.SendAsync(_Request(), AbortToken);

        // then - it is a delivery failure, not a caller cancellation, so it is returned rather than thrown.
        response.Success.Should().BeFalse();
        response.FailureError.Should().NotBeNull();
        response.FailureKind.Should().Be(EmailFailureKind.Unknown);
    }

    [Fact]
    public async Task should_classify_acs_request_failures_and_transport_faults()
    {
        var cases = new (Exception Exception, EmailFailureKind Expected)[]
        {
            (
                new RequestFailedException(400, "suppressed", "EmailAddressSuppressed", null),
                EmailFailureKind.InvalidRecipient
            ),
            (new RequestFailedException(429, "rate limited", "TooManyRequests", null), EmailFailureKind.RateLimited),
            (new RequestFailedException(429, "rate limited", "Other", null), EmailFailureKind.RateLimited),
            (new RequestFailedException(401, "unauthorized", "Unauthorized", null), EmailFailureKind.AuthFailure),
            (new RequestFailedException(403, "forbidden", "Other", null), EmailFailureKind.AuthFailure),
            (new RequestFailedException(400, "bad sender", "DomainNotLinked", null), EmailFailureKind.MessageRejected),
            (new RequestFailedException(400, "bad request", "Other", null), EmailFailureKind.MessageRejected),
            (new RequestFailedException(503, "unavailable", "ServiceUnavailable", null), EmailFailureKind.Transient),
            (
                new RequestFailedException(
                    500,
                    "connect failed",
                    "Other",
                    new SocketException((int)SocketError.ConnectionRefused)
                ),
                EmailFailureKind.Transient
            ),
            (new RequestFailedException(500, "internal error", "InternalError", null), EmailFailureKind.Unknown),
            (new SocketException((int)SocketError.HostNotFound), EmailFailureKind.Transient),
        };

        foreach (var (exception, expected) in cases)
        {
            var sender = new AzureCommunicationEmailSender(new FakeEmailClient(_ => throw exception), _logger);

            var response = await sender.SendAsync(_Request(), AbortToken);

            response.Success.Should().BeFalse();
            response.FailureKind.Should().Be(expected, $"for {exception.Message}");
            response.FailureCode.Should().Be((exception as RequestFailedException)?.ErrorCode);
        }
    }

    [Theory]
    [InlineData("Retry-After", "30", 30_000)]
    [InlineData("retry-after-ms", "2500", 2_500)]
    [InlineData("x-ms-retry-after-ms", "1500", 1_500)]
    public async Task should_surface_retry_after_from_raw_response_headers_on_request_failed(
        string headerName,
        string headerValue,
        int expectedMilliseconds
    )
    {
        using var rawResponse = new FakeAzureResponse(
            429,
            "Too Many Requests",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [headerName] = headerValue }
        );
        var exception = new RequestFailedException(rawResponse);
        var sender = new AzureCommunicationEmailSender(new FakeEmailClient(_ => throw exception), _logger);

        var response = await sender.SendAsync(_Request(), AbortToken);

        response.Success.Should().BeFalse();
        response.FailureKind.Should().Be(EmailFailureKind.RateLimited);
        response.RetryAfter.Should().Be(TimeSpan.FromMilliseconds(expectedMilliseconds));
    }

    [Fact]
    public async Task should_fall_back_to_remaining_retry_after_headers_when_primary_is_unparseable()
    {
        using var raw1 = new FakeAzureResponse(
            429,
            "Too Many Requests",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Retry-After"] = "not-a-delay",
                ["retry-after-ms"] = "2500",
            }
        );
        var sender1 = new AzureCommunicationEmailSender(
            new FakeEmailClient(_ => throw new RequestFailedException(raw1)),
            _logger
        );
        (await sender1.SendAsync(_Request(), AbortToken)).RetryAfter.Should().Be(TimeSpan.FromMilliseconds(2500));

        using var raw2 = new FakeAzureResponse(
            429,
            "Too Many Requests",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Retry-After"] = "",
                ["retry-after-ms"] = "bad",
                ["x-ms-retry-after-ms"] = "1500",
            }
        );
        var sender2 = new AzureCommunicationEmailSender(
            new FakeEmailClient(_ => throw new RequestFailedException(raw2)),
            _logger
        );
        (await sender2.SendAsync(_Request(), AbortToken)).RetryAfter.Should().Be(TimeSpan.FromMilliseconds(1500));
    }

    private sealed class FakeAzureResponse(int status, string reasonPhrase, Dictionary<string, string> headers)
        : Response
    {
        public override int Status => status;

        public override string ReasonPhrase => reasonPhrase;

        public override Stream? ContentStream { get; set; }

        public override string ClientRequestId { get; set; } = string.Empty;

        public override void Dispose() { }

        protected override bool ContainsHeader(string name) => headers.ContainsKey(name);

        protected override IEnumerable<Azure.Core.HttpHeader> EnumerateHeaders() =>
            headers.Select(static kvp => new Azure.Core.HttpHeader(kvp.Key, kvp.Value));

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value) =>
            headers.TryGetValue(name, out value);

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            if (headers.TryGetValue(name, out var value))
            {
                values = [value];

                return true;
            }

            values = null;

            return false;
        }
    }

    private void _AssertLogsHaveNoAddress()
    {
        foreach (var message in _logs.Entries.Select(static e => e.Message))
        {
            message.Should().NotContain(_RecipientAddress).And.NotContain(_SenderAddress);
        }
    }

    private static EmailSendOperation _OperationWith(EmailSendStatus status, string operationId = "op-123")
    {
        var result = EmailModelFactory.EmailSendResult(operationId, status);
        var operation = Substitute.For<EmailSendOperation>();
        operation.Value.Returns(result);
        operation.Id.Returns(operationId);

        return operation;
    }

    private static SendSingleEmailRequest _Request()
    {
        return new SendSingleEmailRequest
        {
            From = new EmailRequestAddress(_SenderAddress),
            Destination = new EmailRequestDestination { ToAddresses = [new EmailRequestAddress(_RecipientAddress)] },
            Subject = "Subject",
            MessageText = "body",
        };
    }

    private sealed class FakeEmailClient(Func<EmailMessage, EmailSendOperation> onSend) : EmailClient
    {
        public override Task<EmailSendOperation> SendAsync(
            WaitUntil waitUntil,
            EmailMessage message,
            CancellationToken cancellationToken = default
        )
        {
            return Task.FromResult(onSend(message));
        }
    }
}
