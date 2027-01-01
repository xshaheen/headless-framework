// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Emails;
using Headless.PushNotifications;
using Headless.Sms;

namespace Headless.Notifications;

/// <summary>
/// Maps provider-specific failure kinds from Email, SMS, and Push senders onto
/// <see cref="NotificationChannelSendOutcome"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="NotificationChannelSendOutcome.Unknown"/> is reserved for ambiguous failures (timeouts, mid-flight
/// cancellations, unclassified transport faults) where the request may have reached the provider. It is never
/// automatically retried.
/// </para>
/// <para>
/// The provider's text goes to <see cref="NotificationChannelSendResult.ProviderErrorText"/> and never to
/// <see cref="NotificationChannelSendResult.FailureError"/>, because it can repeat the address it rejected.
/// </para>
/// <para>
/// Every switch handles unknown and future enum values via the default arm, degrading safely to
/// <see cref="NotificationChannelSendOutcome.Unknown"/>.
/// </para>
/// </remarks>
public static class NotificationFailureClassifier
{
    /// <summary>Classifies an <see cref="EmailFailureKind"/> into a dispatch outcome.</summary>
    public static NotificationChannelSendOutcome ClassifyEmail(EmailFailureKind kind)
    {
        return kind switch
        {
            EmailFailureKind.None => NotificationChannelSendOutcome.Sent,
            EmailFailureKind.Transient or EmailFailureKind.RateLimited => NotificationChannelSendOutcome.Retrying,
            EmailFailureKind.InvalidRecipient
            or EmailFailureKind.AuthFailure
            or EmailFailureKind.QuotaExceeded
            or EmailFailureKind.MessageRejected => NotificationChannelSendOutcome.Failed,
            _ => NotificationChannelSendOutcome.Unknown,
        };
    }

    /// <summary>Classifies an <see cref="SmsFailureKind"/> into a dispatch outcome.</summary>
    public static NotificationChannelSendOutcome ClassifySms(SmsFailureKind kind)
    {
        return kind switch
        {
            SmsFailureKind.None => NotificationChannelSendOutcome.Sent,
            SmsFailureKind.Transient or SmsFailureKind.RateLimited => NotificationChannelSendOutcome.Retrying,
            SmsFailureKind.InvalidRecipient
            or SmsFailureKind.AuthFailure
            or SmsFailureKind.OutOfCredit
            or SmsFailureKind.Configuration => NotificationChannelSendOutcome.Failed,
            _ => NotificationChannelSendOutcome.Unknown,
        };
    }

    /// <summary>Classifies a <see cref="PushFailureKind"/> into a dispatch outcome.</summary>
    public static NotificationChannelSendOutcome ClassifyPush(PushFailureKind kind)
    {
        return kind switch
        {
            PushFailureKind.None => NotificationChannelSendOutcome.Sent,
            PushFailureKind.Transient or PushFailureKind.RateLimited => NotificationChannelSendOutcome.Retrying,
            PushFailureKind.InvalidToken
            or PushFailureKind.AuthFailure
            or PushFailureKind.Configuration
            or PushFailureKind.InvalidPayload => NotificationChannelSendOutcome.Failed,
            _ => NotificationChannelSendOutcome.Unknown,
        };
    }

    /// <summary>Classifies a <see cref="PushNotificationResponse"/> into a <see cref="NotificationChannelSendResult"/>.</summary>
    public static NotificationChannelSendResult ClassifyPush(PushNotificationResponse response)
    {
        Argument.IsNotNull(response);

        if (response.IsSucceeded())
        {
            return NotificationChannelSendResult.Sent(response.MessageId);
        }

        if (response.IsUnregistered())
        {
            return NotificationChannelSendResult.Fail(
                nameof(PushFailureKind.InvalidToken),
                "Push token or subscription is unregistered.",
                isUnregisteredToken: true,
                response.FailureCode
            );
        }

        return _ToSendResult(
            ClassifyPush(response.FailureKind),
            response.FailureKind.ToString(),
            response.FailureCode,
            response.FailureError,
            summary: "Push notification failed.",
            isUnregisteredToken: response.FailureKind == PushFailureKind.InvalidToken,
            retryAfter: response.RetryAfter
        );
    }

    /// <summary>Classifies a <see cref="SendSingleEmailResponse"/> into a <see cref="NotificationChannelSendResult"/>.</summary>
    public static NotificationChannelSendResult ClassifyEmail(SendSingleEmailResponse response)
    {
        Argument.IsNotNull(response);

        if (response.Success)
        {
            return NotificationChannelSendResult.Sent(response.ProviderMessageId);
        }

        return _ToSendResult(
            ClassifyEmail(response.FailureKind),
            response.FailureKind.ToString(),
            response.FailureCode,
            response.FailureError,
            summary: "Email notification failed.",
            retryAfter: response.RetryAfter
        );
    }

    /// <summary>Classifies a <see cref="SendSingleSmsResponse"/> into a <see cref="NotificationChannelSendResult"/>.</summary>
    public static NotificationChannelSendResult ClassifySms(SendSingleSmsResponse response)
    {
        Argument.IsNotNull(response);

        if (response.Success)
        {
            return NotificationChannelSendResult.Sent(response.ProviderMessageId);
        }

        return _ToSendResult(
            ClassifySms(response.FailureKind),
            response.FailureKind.ToString(),
            response.FailureCode,
            response.FailureError,
            summary: "SMS notification failed."
        );
    }

    private static NotificationChannelSendResult _ToSendResult(
        NotificationChannelSendOutcome outcome,
        string kindTag,
        string? code,
        string? providerErrorText,
        string summary,
        bool isUnregisteredToken = false,
        TimeSpan? retryAfter = null
    )
    {
        return outcome switch
        {
            NotificationChannelSendOutcome.Retrying => NotificationChannelSendResult.Retry(
                kindTag,
                summary,
                code,
                providerErrorText
            ) with
            {
                RetryAfter = retryAfter,
            },
            NotificationChannelSendOutcome.Failed => NotificationChannelSendResult.Fail(
                kindTag,
                summary,
                isUnregisteredToken,
                code,
                providerErrorText
            ),
            _ => NotificationChannelSendResult.Unknown(kindTag, summary, code, providerErrorText),
        };
    }
}
