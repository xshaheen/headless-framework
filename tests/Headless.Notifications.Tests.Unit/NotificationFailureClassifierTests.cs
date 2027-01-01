// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Notifications;
using Headless.PushNotifications;
using Headless.Sms;
using Headless.Testing.Tests;

namespace Tests;

public sealed class NotificationFailureClassifierTests : TestBase
{
    [Theory]
    [InlineData(EmailFailureKind.None, NotificationChannelSendOutcome.Sent)]
    [InlineData(EmailFailureKind.Transient, NotificationChannelSendOutcome.Retrying)]
    [InlineData(EmailFailureKind.RateLimited, NotificationChannelSendOutcome.Retrying)]
    [InlineData(EmailFailureKind.InvalidRecipient, NotificationChannelSendOutcome.Failed)]
    [InlineData(EmailFailureKind.AuthFailure, NotificationChannelSendOutcome.Failed)]
    [InlineData(EmailFailureKind.QuotaExceeded, NotificationChannelSendOutcome.Failed)]
    [InlineData(EmailFailureKind.MessageRejected, NotificationChannelSendOutcome.Failed)]
    [InlineData(EmailFailureKind.Unknown, NotificationChannelSendOutcome.Unknown)]
    [InlineData((EmailFailureKind)999, NotificationChannelSendOutcome.Unknown)]
    public void should_classify_email_failure_kinds(
        EmailFailureKind failureKind,
        NotificationChannelSendOutcome expected
    )
    {
        NotificationFailureClassifier.ClassifyEmail(failureKind).Should().Be(expected);
    }

    [Theory]
    [InlineData(SmsFailureKind.None, NotificationChannelSendOutcome.Sent)]
    [InlineData(SmsFailureKind.Transient, NotificationChannelSendOutcome.Retrying)]
    [InlineData(SmsFailureKind.RateLimited, NotificationChannelSendOutcome.Retrying)]
    [InlineData(SmsFailureKind.InvalidRecipient, NotificationChannelSendOutcome.Failed)]
    [InlineData(SmsFailureKind.AuthFailure, NotificationChannelSendOutcome.Failed)]
    [InlineData(SmsFailureKind.OutOfCredit, NotificationChannelSendOutcome.Failed)]
    [InlineData(SmsFailureKind.Configuration, NotificationChannelSendOutcome.Failed)]
    [InlineData(SmsFailureKind.Unknown, NotificationChannelSendOutcome.Unknown)]
    [InlineData((SmsFailureKind)999, NotificationChannelSendOutcome.Unknown)]
    public void should_classify_sms_failure_kinds(SmsFailureKind failureKind, NotificationChannelSendOutcome expected)
    {
        NotificationFailureClassifier.ClassifySms(failureKind).Should().Be(expected);
    }

    [Theory]
    [InlineData(PushFailureKind.Transient, NotificationChannelSendOutcome.Retrying, false)]
    [InlineData(PushFailureKind.RateLimited, NotificationChannelSendOutcome.Retrying, false)]
    [InlineData(PushFailureKind.InvalidToken, NotificationChannelSendOutcome.Failed, true)]
    [InlineData(PushFailureKind.AuthFailure, NotificationChannelSendOutcome.Failed, false)]
    [InlineData(PushFailureKind.Configuration, NotificationChannelSendOutcome.Failed, false)]
    [InlineData(PushFailureKind.InvalidPayload, NotificationChannelSendOutcome.Failed, false)]
    [InlineData(PushFailureKind.Unknown, NotificationChannelSendOutcome.Unknown, false)]
    [InlineData((PushFailureKind)999, NotificationChannelSendOutcome.Unknown, false)]
    public void should_classify_push_failure_kinds(
        PushFailureKind failureKind,
        NotificationChannelSendOutcome expectedOutcome,
        bool expectedUnregistered
    )
    {
        var response = PushNotificationResponse.Failed("token-1", "provider failure", failureKind);
        var result = NotificationFailureClassifier.ClassifyPush(response);

        result.Outcome.Should().Be(expectedOutcome);
        result.IsUnregisteredToken.Should().Be(expectedUnregistered);
    }

    [Fact]
    public void should_keep_the_wait_a_provider_asks_for_on_a_retryable_failure()
    {
        var wait = TimeSpan.FromSeconds(90);

        NotificationFailureClassifier
            .ClassifyEmail(SendSingleEmailResponse.Failed("busy", EmailFailureKind.RateLimited, wait))
            .RetryAfter.Should()
            .Be(wait);
        NotificationFailureClassifier
            .ClassifyPush(
                PushNotificationResponse.Failed("client-1", "busy", PushFailureKind.RateLimited, retryAfter: wait)
            )
            .RetryAfter.Should()
            .Be(wait);
        NotificationFailureClassifier
            .ClassifyPush(PushNotificationResponse.Failed("client-1", "busy", PushFailureKind.RateLimited))
            .RetryAfter.Should()
            .BeNull();
    }

    [Fact]
    public void should_classify_unregistered_push_response_as_permanent_failure()
    {
        var response = PushNotificationResponse.Unregistered("dead-token");
        var result = NotificationFailureClassifier.ClassifyPush(response);

        result.Outcome.Should().Be(NotificationChannelSendOutcome.Failed);
        result.IsUnregisteredToken.Should().BeTrue();
        result.FailureKind.Should().Be(nameof(PushFailureKind.InvalidToken));
    }
}
