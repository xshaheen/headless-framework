// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Sockets;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Twilio.Clients;
using Twilio.Exceptions;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;

namespace Headless.Sms.Twilio;

/// <summary>
/// SMS sender implementation using Twilio's Messages API.
/// </summary>
/// <remarks>
/// <para>
/// Turns every provider and transport failure into a code-only <see cref="SendSingleSmsResponse"/> and log entry:
/// Twilio's error messages can quote the destination phone number, and edge HTML error pages can echo request data,
/// so no raw provider error text leaves this sender.
/// </para>
/// <para>
/// Accepts <see cref="ITwilioRestClient"/> for testability. Register a custom client via DI before
/// <c>AddHeadlessSms</c> or let <c>UseTwilio</c> build one from <see cref="TwilioSmsOptions"/>.
/// </para>
/// </remarks>
internal sealed class TwilioSmsSender(
    ITwilioRestClient client,
    TwilioResponseStatusCapture statusCapture,
    IOptionsMonitor<TwilioSmsOptions> optionsMonitor,
    string? optionsName,
    ILogger<TwilioSmsSender> logger
) : ISmsSender
{
    private const int _TooManyRequestsError = 20429;

    private static readonly FrozenSet<int> _AuthErrors = FrozenSet.ToFrozenSet([
        20003, // Permission Denied / Authentication Error.
        20005, // Account not active.
        20008, // Resource not accessible with Test Account Credentials.
    ]);

    private static readonly FrozenSet<int> _InvalidRecipientErrors = FrozenSet.ToFrozenSet([
        21211, // Invalid 'To' phone number.
        21214, // 'To' phone number cannot be reached.
        21408, // Permission to send an SMS has not been enabled for the region indicated by the 'To' number.
        21610, // Attempt to send to unsubscribed recipient (STOP / opted out).
        21612, // The 'To' phone number is not currently reachable via SMS.
        21614, // 'To' number is not a valid mobile number.
        30006, // Landline or unreachable carrier.
    ]);

    // Sender or account configuration the provider refuses on every send until someone changes it.
    private static readonly FrozenSet<int> _ConfigurationErrors = FrozenSet.ToFrozenSet([
        21212, // Invalid 'From' number.
        21606, // 'From' number is not a valid message-capable Twilio number for this account.
        21659, // 'From' is not a Twilio phone number, or short code country mismatch.
        21660, // Mismatch between the 'From' number and the account.
        21703, // The Messaging Service has no phone number available to send the message.
        21704, // The Messaging Service contains no phone numbers.
        30029, // Invalid ContentRetention: the account is not enabled for Message Redaction.
        30030, // Invalid AddressRetention: the account is not enabled for Message Redaction.
    ]);

    // Snapshot for this instance's options name — never CurrentValue, which binds the default options and
    // would bleed configuration across keyed instances.
    private readonly TwilioSmsOptions _options = optionsMonitor.Get(optionsName);

    public async ValueTask<SendSingleSmsResponse> SendAsync(
        SendSingleSmsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Destination);
        Argument.IsNotEmpty(request.Text);

        // The Twilio SDK does not accept a CancellationToken on its send path, and abandoning a request already
        // in flight would misreport a send that may have been delivered. Honor cancellation up to dispatch only.
        cancellationToken.ThrowIfCancellationRequested();

        var createOptions = _BuildCreateOptions(request, _options);
        using var status = statusCapture.Begin();

        MessageResource response;

        try
        {
            response = await MessageResource.CreateAsync(createOptions, client).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // ISmsSender reports every provider and transport failure as a result, never throws.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            var (error, kind) = Classify(exception, status.Status);
            logger.LogFailedToSendSms(destinationCount: 1, error, kind);

            return SendSingleSmsResponse.Failed(error, kind, _ProviderCode(exception));
        }

        if (response is null)
        {
            const string error = "twilio:unknown";
            logger.LogFailedToSendSms(destinationCount: 1, error, SmsFailureKind.Unknown);

            return SendSingleSmsResponse.Failed(error, SmsFailureKind.Unknown);
        }

        if (response.ErrorCode is { } errorCode)
        {
            var error = _CodeError(errorCode);
            var kind = _ClassifyApiFailure(status: 0, errorCode);
            logger.LogFailedToSendSms(destinationCount: 1, error, kind);

            return SendSingleSmsResponse.Failed(error, kind, errorCode.ToString(CultureInfo.InvariantCulture));
        }

        if (string.IsNullOrWhiteSpace(response.Sid) || _IsFailedStatus(response.Status))
        {
            const string error = "twilio:unknown";
            logger.LogFailedToSendSms(destinationCount: 1, error, SmsFailureKind.Unknown);

            return SendSingleSmsResponse.Failed(error, SmsFailureKind.Unknown);
        }

        return SendSingleSmsResponse.Succeeded(response.Sid);
    }

    /// <summary>
    /// Classifies a failed Twilio send from the exception type, Twilio error code, and HTTP status — never from
    /// provider message text. <paramref name="capturedStatus"/> supplies the transport HTTP status when the SDK's
    /// exception carries none (for example an HTML 502 from Twilio's edge).
    /// </summary>
    internal static (string Error, SmsFailureKind Kind) Classify(Exception exception, int capturedStatus)
    {
        int code;
        int status;

        if (exception is ApiException api)
        {
            code = api.Code;
            status = api.Status;
        }
        else if (exception is ApiStandardException standard)
        {
            code = standard.Code;
            status = standard.Status;
        }
        else if (
            exception
            is ApiConnectionException
                or HttpRequestException
                or SocketException
                or BrokenCircuitException
                or RateLimiterRejectedException
                or TimeoutException
                or TaskCanceledException
        )
        {
            return ("twilio:connection", SmsFailureKinds.FromException(exception));
        }
        else if (capturedStatus != 0)
        {
            return (_HttpStatusError(capturedStatus), _ClassifyApiFailure(capturedStatus, code: 0));
        }
        else
        {
            return ("twilio:unknown", SmsFailureKinds.FromException(exception));
        }

        if (status == 0)
        {
            status = capturedStatus;
        }

        var error =
            code != 0 ? _CodeError(code)
            : status != 0 ? _HttpStatusError(status)
            : "twilio:unknown";

        return (error, _ClassifyApiFailure(status, code));
    }

    private static SmsFailureKind _ClassifyApiFailure(int status, int code)
    {
        return status switch
        {
            401 => SmsFailureKind.AuthFailure,
            _ when _AuthErrors.Contains(code) => SmsFailureKind.AuthFailure,
            _ when _InvalidRecipientErrors.Contains(code) => SmsFailureKind.InvalidRecipient,
            _ when _ConfigurationErrors.Contains(code) => SmsFailureKind.Configuration,
            429 => SmsFailureKind.RateLimited,
            _ when code == _TooManyRequestsError => SmsFailureKind.RateLimited,
            >= 500 and < 600 => SmsFailureKind.Transient,
            403 => SmsFailureKind.AuthFailure,
            _ => SmsFailureKind.Unknown,
        };
    }

    private static CreateMessageOptions _BuildCreateOptions(SendSingleSmsRequest request, TwilioSmsOptions options)
    {
        var createOptions = new CreateMessageOptions(new PhoneNumber(request.Destination.ToString(hasPlusPrefix: true)))
        {
            Body = request.Text,
            StatusCallback = _BuildStatusCallbackUri(
                options.StatusCallbackUrl,
                options.StatusCallbackMessageIdQueryParameter,
                request.MessageId
            ),
            ContentRetention = _MapContentRetention(options.ContentRetention),
            AddressRetention = _MapAddressRetention(options.AddressRetention),
            ValidityPeriod = options.ValidityPeriod is { } validity ? (int)validity.TotalSeconds : null,
            SmartEncoded = options.SmartEncoded,
            ShortenUrls = options.ShortenUrls,
        };

        if (!string.IsNullOrEmpty(options.MessagingServiceSid))
        {
            createOptions.MessagingServiceSid = options.MessagingServiceSid;
        }
        else if (!string.IsNullOrEmpty(options.From))
        {
            createOptions.From = new PhoneNumber(options.From);
        }

        return createOptions;
    }

    private static Uri? _BuildStatusCallbackUri(string? url, string? messageIdQueryParameter, string? messageId)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        if (string.IsNullOrEmpty(messageIdQueryParameter) || string.IsNullOrEmpty(messageId))
        {
            return new Uri(url, UriKind.Absolute);
        }

        var separator =
            !url.Contains('?', StringComparison.Ordinal) ? "?"
            : url.EndsWith('?', StringComparison.Ordinal) || url.EndsWith('&', StringComparison.Ordinal) ? string.Empty
            : "&";

        var encodedName = Uri.EscapeDataString(messageIdQueryParameter);
        var encodedValue = Uri.EscapeDataString(messageId);

        return new Uri($"{url}{separator}{encodedName}={encodedValue}", UriKind.Absolute);
    }

    private static MessageResource.ContentRetentionEnum? _MapContentRetention(TwilioContentRetention? retention)
    {
        return retention switch
        {
            TwilioContentRetention.Retain => MessageResource.ContentRetentionEnum.Retain,
            TwilioContentRetention.Discard => MessageResource.ContentRetentionEnum.Discard,
            _ => null,
        };
    }

    private static MessageResource.AddressRetentionEnum? _MapAddressRetention(TwilioAddressRetention? retention)
    {
        return retention switch
        {
            TwilioAddressRetention.Retain => MessageResource.AddressRetentionEnum.Retain,
            TwilioAddressRetention.Obfuscate => MessageResource.AddressRetentionEnum.Obfuscate,
            _ => null,
        };
    }

    private static bool _IsFailedStatus(MessageResource.StatusEnum? status)
    {
        return status == MessageResource.StatusEnum.Failed
            || status == MessageResource.StatusEnum.Undelivered
            || status == MessageResource.StatusEnum.Canceled;
    }

    // Twilio's own error number, without the prefix, so it reads the same as the ErrorCode of a status callback.
    private static string? _ProviderCode(Exception exception)
    {
        var code = exception switch
        {
            ApiException api => api.Code,
            ApiStandardException standard => standard.Code,
            _ => 0,
        };

        return code == 0 ? null : code.ToString(CultureInfo.InvariantCulture);
    }

    private static string _CodeError(int code) => $"twilio:{code.ToString(CultureInfo.InvariantCulture)}";

    private static string _HttpStatusError(int status) =>
        $"twilio:http-{status.ToString(CultureInfo.InvariantCulture)}";
}
