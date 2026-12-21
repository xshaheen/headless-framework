// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.Runtime;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Headless.Messaging;
using Headless.Messaging.Aws;
using Headless.Testing.Tests;

namespace Tests;

public sealed class AwsBrokerFailureTests : TestBase
{
    [Fact]
    public void should_count_a_network_failure_or_an_unavailable_service()
    {
        AwsBrokerFailures
            .IsUnreachable(new AmazonServiceException("down", new HttpRequestException("refused")))
            .Should()
            .BeTrue();
        AwsBrokerFailures
            .IsUnreachable(new AmazonServiceException("unavailable") { StatusCode = HttpStatusCode.ServiceUnavailable })
            .Should()
            .BeTrue();
    }

    [Fact]
    public void should_not_count_a_refusal_such_as_a_missing_topic()
    {
        AwsBrokerFailures
            .IsUnreachable(new AmazonServiceException("not found") { StatusCode = HttpStatusCode.NotFound })
            .Should()
            .BeFalse();
    }

    private static readonly OperateError _Errors = new() { Code = "400", Description = "refused" };

    // Serializable case labels (xUnit1045) instead of a TheoryData carrying non-serializable exceptions.
    private static readonly Dictionary<string, Func<Exception>> _RejectedMessages = new(StringComparer.Ordinal)
    {
        ["sqs-invalid-parameter-value"] = () =>
            new AmazonSQSException("Message must be shorter than 262144 bytes.")
            {
                ErrorCode = "InvalidParameterValue",
                StatusCode = HttpStatusCode.BadRequest,
            },
        ["sqs-invalid-message-contents"] = () => new InvalidMessageContentsException("invalid characters"),
        ["sns-invalid-parameter"] = () => new InvalidParameterException("Invalid parameter: Message too long"),
        ["sns-invalid-parameter-value"] = () => new InvalidParameterValueException("Invalid parameter value"),
    };

    private static readonly Dictionary<string, Func<Exception>> _DeniedSends = new(StringComparer.Ordinal)
    {
        ["sns-authorization-error"] = () => new AuthorizationErrorException("not authorized"),
        ["sqs-kms-access-denied"] = () => new KmsAccessDeniedException("kms denied"),
        ["sns-kms-access-denied"] = () => new KMSAccessDeniedException("kms denied"),
        ["access-denied-exception-code"] = () =>
            new AmazonSQSException("denied")
            {
                ErrorCode = "AccessDeniedException",
                StatusCode = HttpStatusCode.BadRequest,
            },
        ["access-denied-code"] = () =>
            new AmazonSQSException("denied") { ErrorCode = "AccessDenied", StatusCode = HttpStatusCode.Forbidden },
    };

    public static TheoryData<string> RejectedMessages => [.. _RejectedMessages.Keys];

    public static TheoryData<string> DeniedSends => [.. _DeniedSends.Keys];

    [Theory]
    [MemberData(nameof(RejectedMessages))]
    public void should_end_a_message_the_service_rejected_as_invalid_for_good(string rejection)
    {
        var result = AwsBrokerFailures.SendFailed(_RejectedMessages[rejection](), _Errors);

        result.IsPermanent.Should().BeTrue();
        result.IsBrokerUnreachable.Should().BeFalse();
        result.Exception!.Message.Should().Contain("ClaimCheck(");
    }

    [Theory]
    [MemberData(nameof(DeniedSends))]
    public void should_end_a_send_the_credentials_may_not_perform_for_good(string denial)
    {
        var exception = _DeniedSends[denial]();

        var result = AwsBrokerFailures.SendFailed(exception, _Errors);

        result.IsPermanent.Should().BeTrue();
        result.IsBrokerUnreachable.Should().BeFalse();
        result.Exception!.InnerException.Should().BeSameAs(exception);
    }

    [Fact]
    public void should_keep_retrying_a_missing_queue_or_throttling()
    {
        Exception[] retryable =
        [
            new QueueDoesNotExistException("missing"),
            new AmazonServiceException("throttled")
            {
                ErrorCode = "Throttling",
                StatusCode = HttpStatusCode.BadRequest,
            },
        ];

        foreach (var exception in retryable)
        {
            var result = AwsBrokerFailures.SendFailed(exception, _Errors);
            result.Succeeded.Should().BeFalse();
            result.IsPermanent.Should().BeFalse();
        }
    }
}
