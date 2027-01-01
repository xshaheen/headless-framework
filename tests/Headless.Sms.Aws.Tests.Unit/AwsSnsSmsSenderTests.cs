// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.Aws;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute.ExceptionExtensions;

namespace Tests;

public sealed class AwsSnsSmsSenderTests : TestBase
{
    private static AwsSnsSmsSender _CreateSender(
        IAmazonSimpleNotificationService client,
        ILogger<AwsSnsSmsSender>? logger = null
    )
    {
        var options = new OptionsMonitorWrapper<AwsSnsSmsOptions>(
            new AwsSnsSmsOptions { SenderId = "SENDER", MaxPrice = null }
        );

        return new AwsSnsSmsSender(client, options, optionsName: null, logger ?? NullLogger<AwsSnsSmsSender>.Instance);
    }

    [Fact]
    public async Task should_succeed_and_carry_the_provider_message_id()
    {
        var client = Substitute.For<IAmazonSimpleNotificationService>();
        client
            .PublishAsync(Arg.Any<PublishRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PublishResponse { MessageId = "msg-1", HttpStatusCode = HttpStatusCode.OK });

        var result = await _CreateSender(client).SendAsync(SmsRequests.Single(), AbortToken);
        result.Success.Should().BeTrue();
        result.ProviderMessageId.Should().Be("msg-1");
    }

    [Fact]
    public async Task should_send_the_phone_number_in_e164_format()
    {
        var client = Substitute.For<IAmazonSimpleNotificationService>();
        client
            .PublishAsync(Arg.Any<PublishRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PublishResponse { MessageId = "msg-1", HttpStatusCode = HttpStatusCode.OK });

        _ = await _CreateSender(client).SendAsync(SmsRequests.Single(code: 20, number: "1001234567"), AbortToken);
        await client
            .Received(1)
            .PublishAsync(Arg.Is<PublishRequest>(r => r.PhoneNumber == "+201001234567"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_fail_on_non_success_status_code()
    {
        var client = Substitute.For<IAmazonSimpleNotificationService>();
        client
            .PublishAsync(Arg.Any<PublishRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PublishResponse { HttpStatusCode = HttpStatusCode.BadRequest });

        var result = await _CreateSender(client).SendAsync(SmsRequests.Single(), AbortToken);
        result.Success.Should().BeFalse();

        // SNS signals errors as typed exceptions; a non-throwing non-success status has no documented meaning.
        result.FailureKind.Should().Be(SmsFailureKind.Unknown);
    }

    [Theory]
    [InlineData(nameof(AuthorizationErrorException), SmsFailureKind.AuthFailure)]
    [InlineData(nameof(InvalidSecurityException), SmsFailureKind.AuthFailure)]
    [InlineData(nameof(ThrottledException), SmsFailureKind.RateLimited)]
    [InlineData(nameof(OptedOutException), SmsFailureKind.InvalidRecipient)]
    [InlineData(nameof(InternalErrorException), SmsFailureKind.Transient)]
    [InlineData(nameof(InvalidParameterException), SmsFailureKind.Unknown)]
    public async Task should_classify_failures_from_the_sns_typed_exception_contract(
        string exceptionKind,
        SmsFailureKind expected
    )
    {
        var exception = _CreateSnsException(exceptionKind);
        var client = Substitute.For<IAmazonSimpleNotificationService>();
        client.PublishAsync(Arg.Any<PublishRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(exception);

        var result = await _CreateSender(client).SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureError.Should().Be(exception.Message);
        result.FailureKind.Should().Be(expected);
        result.FailureCode.Should().Be(exception.ErrorCode);
    }

    [Fact]
    public async Task should_return_unknown_failure_on_sdk_timeout_when_caller_did_not_cancel()
    {
        var client = Substitute.For<IAmazonSimpleNotificationService>();
        client
            .PublishAsync(Arg.Any<PublishRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("Timed out.", new TimeoutException()));

        var result = await _CreateSender(client).SendAsync(SmsRequests.Single(), AbortToken);

        result.Success.Should().BeFalse();
        result.FailureKind.Should().Be(SmsFailureKind.Unknown);
    }

    [Fact]
    public async Task should_not_log_raw_provider_exception_message()
    {
        const string phoneNumber = "1001234567";
        var exception = new InvalidParameterException(
            $"Invalid parameter: PhoneNumber +20{phoneNumber} is not valid",
            Amazon.Runtime.ErrorType.Sender,
            "InvalidParameter",
            "req-123",
            HttpStatusCode.BadRequest
        );
        var client = Substitute.For<IAmazonSimpleNotificationService>();
        client.PublishAsync(Arg.Any<PublishRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(exception);
        using var loggerProvider = new RecordingLoggerProvider();

        var result = await _CreateSender(client, loggerProvider.CreateLogger<AwsSnsSmsSender>())
            .SendAsync(SmsRequests.Single(code: 20, number: phoneNumber), AbortToken);

        result.Success.Should().BeFalse();
        var entry = loggerProvider.Entries.Should().ContainSingle().Subject;
        entry.Exception.Should().BeNull();
        entry.Message.Should().Contain("InvalidParameter").And.Contain("req-123").And.NotContain(phoneNumber);
    }

    private static AmazonSimpleNotificationServiceException _CreateSnsException(string exceptionKind)
    {
        return exceptionKind switch
        {
            nameof(AuthorizationErrorException) => new AuthorizationErrorException("denied"),
            nameof(InvalidSecurityException) => new InvalidSecurityException("bad signature"),
            nameof(ThrottledException) => new ThrottledException("slow down"),
            nameof(OptedOutException) => new OptedOutException("recipient opted out"),
            nameof(InternalErrorException) => new InternalErrorException("internal error"),
            nameof(InvalidParameterException) => new InvalidParameterException("bad request"),
            _ => throw new ArgumentOutOfRangeException(nameof(exceptionKind), exceptionKind, message: null),
        };
    }
}
