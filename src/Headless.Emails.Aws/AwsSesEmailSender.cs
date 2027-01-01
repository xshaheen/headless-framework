// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace Headless.Emails.Aws;

/*
 * API Docs
 * https://docs.aws.amazon.com/ses/latest/APIReference/Welcome.html
 */
/// <summary>
/// <see cref="IEmailSender"/> implementation backed by Amazon Simple Email Service v2 (SES).
/// </summary>
/// <remarks>
/// When the request contains no attachments and at most 15 custom headers the structured SES API path is used
/// (<c>SendEmailRequest</c> with a <c>Simple</c> content block). When attachments (including inline CID
/// attachments) or more than 15 custom headers are present the message is serialized to a raw MIME stream and
/// sent via the <c>Raw</c> content path. <see cref="SendSingleEmailRequest.ReplyTo"/>,
/// <see cref="SendSingleEmailRequest.Headers"/>, and <see cref="SendSingleEmailRequest.Tags"/> are forwarded on
/// both paths; <see cref="SendSingleEmailRequest.IdempotencyKey"/> is silently ignored because SES has no native
/// request idempotency key. Every SES-side rejection — surfaced by the SDK as a typed
/// <see cref="AmazonSimpleEmailServiceV2Exception"/> (message rejected, account suspended, throttled,
/// quota exceeded, …) — plus any transport fault is returned as a failed
/// <see cref="SendSingleEmailResponse"/>; only <see cref="OperationCanceledException"/> and argument
/// validation propagate. The failed response surfaces the provider's raw error message, but log output
/// deliberately excludes PII (addresses) and the exception message (which can embed a rejected address),
/// recording only the SES error code, HTTP status, and request id.
/// </remarks>
internal sealed class AwsSesEmailSender(
    IAmazonSimpleEmailServiceV2 ses,
    ILogger<AwsSesEmailSender> logger,
    string? configurationSetName = null
) : IEmailSender
{
    private const string _Charset = "UTF-8";

    // SES v2 Simple Message.Headers accepts at most 15 custom headers; larger header sets use the Raw MIME path.
    private const int _MaxSimpleHeaders = 15;

    // Clone once: the hidden-Bcc format options are identical for every send, but the clone (plus its
    // collections) used to be rebuilt per attachment-bearing message.
    private static readonly FormatOptions _RawFormatOptions = _CreateRawFormatOptions();

    private static FormatOptions _CreateRawFormatOptions()
    {
        var formatOptions = FormatOptions.Default.Clone();
        formatOptions.HiddenHeaders.Add(HeaderId.Bcc);

        return formatOptions;
    }

    // SES parses envelope addresses as RFC 5322 mailboxes: a display name with specials (`,` `"` `<` `;`)
    // must be a quoted-string and a non-ASCII one an RFC 2047 encoded-word, or SES rejects the send.
    // MimeKit applies both; the widest line length keeps it from folding a long name with a CRLF, which an
    // envelope string cannot carry.
    private static readonly FormatOptions _AddressFormatOptions = _CreateAddressFormatOptions();

    private static FormatOptions _CreateAddressFormatOptions()
    {
        var formatOptions = FormatOptions.Default.Clone();
        formatOptions.MaxLineLength = 998; // The RFC 5322 line limit, the widest MimeKit accepts.

        return formatOptions;
    }

    /// <summary>
    /// Sends a single email via Amazon SES v2.
    /// </summary>
    /// <param name="request">The email message to send.</param>
    /// <param name="cancellationToken">Token used to cancel the send operation.</param>
    /// <returns>
    /// A successful response carrying the SES message id when SES accepts the message; a failed response
    /// (surfacing the provider's error message) for a SES rejection, transport fault, or non-2xx status.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the request has neither an HTML nor a text body (via <see cref="SendSingleEmailRequest.EnsureHasBody"/>).
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled during the send.
    /// </exception>
    public async ValueTask<SendSingleEmailResponse> SendAsync(
        SendSingleEmailRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        request.Validate();

        if (request.Attachments.Count == 0 && request.Headers.Count <= _MaxSimpleHeaders)
        {
            var simpleRequest = _MapToSendEmailRequest(request);

            return await _SendAsync(simpleRequest, cancellationToken).ConfigureAwait(false);
        }

        using var mimeMessage = await request.ConvertToMimeMessageAsync(cancellationToken).ConfigureAwait(false);

        // SES delivers a raw message to the envelope recipients in Destination. Set them explicitly
        // (To/Cc/Bcc) and hide the Bcc header from the serialized MIME so BCC recipients are never
        // disclosed to the other recipients regardless of how SES treats raw Bcc headers.
        var formatOptions = _RawFormatOptions;

        await using var memoryStream = new MemoryStream();
        await mimeMessage.WriteToAsync(formatOptions, memoryStream, cancellationToken).ConfigureAwait(false);

        var rawRequest = new SendEmailRequest
        {
            FromEmailAddress = _FormatAddress(request.From),
            Destination = _MapToDestination(request),
            EmailTags = _MapToEmailTags(request),
            ConfigurationSetName = configurationSetName,
            Content = new EmailContent { Raw = new RawMessage { Data = memoryStream } },
        };

        return await _SendAsync(rawRequest, cancellationToken).ConfigureAwait(false);
    }

    #region Helpers

    private async Task<SendSingleEmailResponse> _SendAsync(
        SendEmailRequest request,
        CancellationToken cancellationToken
    )
    {
        SendEmailResponse response;

        try
        {
            response = await ses.SendEmailAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only the caller's own cancellation propagates per the IEmailSender contract. A non-caller
            // cancellation — for example an AWS SDK internal HttpClient timeout surfacing as a
            // TaskCanceledException while the caller's token is NOT cancelled — is a delivery failure and
            // falls through to the general handler below.
            throw;
        }
        catch (AmazonSimpleEmailServiceV2Exception ex)
        {
            // The SES SDK signals every service-side rejection as a typed exception. Return it as a failed
            // response (contract: never throw for a provider error). Log only non-PII tracking fields — the
            // exception message can embed the rejected recipient address, so it is surfaced to the caller in
            // the response but never written to a log sink.
            logger.LogSesRejectedEmail(ex.ErrorCode, (int)ex.StatusCode, ex.RequestId);

            return SendSingleEmailResponse.FromException(ex, _ClassifySesException(ex), failureCode: ex.ErrorCode);
        }
        catch (Exception ex)
        {
            // Transport/SDK faults (connection reset, DNS, serialization) also become a failed response.
            // Log the exception type only — its message may carry request detail we do not want in logs.
            logger.LogSesSendFailed(ex.GetType().Name);

            return SendSingleEmailResponse.FromException(ex, EmailFailureKinds.FromException(ex));
        }

        if (response.HttpStatusCode.IsSuccessStatusCode())
        {
            return SendSingleEmailResponse.Succeeded(response.MessageId);
        }

        // Log only the non-PII tracking fields from the AWS response, not the whole
        // object — recipient/sender addresses must not leak into log sinks.
        logger.LogFailedToSendEmail(
            (int)response.HttpStatusCode,
            response.ResponseMetadata?.RequestId,
            response.MessageId
        );

        return SendSingleEmailResponse.Failed(
            "Failed to send an email to the recipient.",
            _ClassifyStatusCode(response.HttpStatusCode)
        );
    }

    private static EmailFailureKind _ClassifySesException(AmazonSimpleEmailServiceV2Exception exception)
    {
        return exception switch
        {
            Amazon.SimpleEmailV2.Model.TooManyRequestsException => EmailFailureKind.RateLimited,
            LimitExceededException or AccountSuspendedException or SendingPausedException =>
                EmailFailureKind.QuotaExceeded,
            MessageRejectedException
            or MailFromDomainNotVerifiedException
            or BadRequestException
            or NotFoundException => EmailFailureKind.MessageRejected,
            _ => _ClassifySesErrorCode(exception.ErrorCode) ?? _ClassifyStatusCode(exception.StatusCode),
        };
    }

    private static EmailFailureKind? _ClassifySesErrorCode(string? errorCode)
    {
        return errorCode switch
        {
            "Throttling" or "ThrottlingException" or "TooManyRequestsException" => EmailFailureKind.RateLimited,
            "AccessDenied"
            or "AccessDeniedException"
            or "InvalidClientTokenId"
            or "SignatureDoesNotMatch"
            or "UnrecognizedClientException" => EmailFailureKind.AuthFailure,
            "LimitExceededException" or "AccountSuspendedException" or "SendingPausedException" =>
                EmailFailureKind.QuotaExceeded,
            "MessageRejected" or "MailFromDomainNotVerifiedException" or "BadRequestException" or "NotFoundException" =>
                EmailFailureKind.MessageRejected,
            _ => null,
        };
    }

    private static EmailFailureKind _ClassifyStatusCode(HttpStatusCode statusCode)
    {
        return statusCode switch
        {
            HttpStatusCode.TooManyRequests => EmailFailureKind.RateLimited,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => EmailFailureKind.AuthFailure,
            HttpStatusCode.BadRequest
            or HttpStatusCode.NotFound
            or HttpStatusCode.Conflict
            or HttpStatusCode.UnprocessableEntity => EmailFailureKind.MessageRejected,
            HttpStatusCode.ServiceUnavailable => EmailFailureKind.Transient,
            _ => EmailFailureKind.Unknown,
        };
    }

    private SendEmailRequest _MapToSendEmailRequest(SendSingleEmailRequest request)
    {
        return new SendEmailRequest
        {
            FromEmailAddress = _FormatAddress(request.From),
            Destination = _MapToDestination(request),
            ReplyToAddresses = request.ReplyTo.Count > 0 ? [.. request.ReplyTo.Select(_FormatAddress)] : null,
            EmailTags = _MapToEmailTags(request),
            ConfigurationSetName = configurationSetName,
            Content = new EmailContent
            {
                Simple = new Message
                {
                    Subject = new Content { Charset = _Charset, Data = request.Subject },
                    Body = new Body
                    {
                        Html = string.IsNullOrWhiteSpace(request.MessageHtml)
                            ? null
                            : new Content { Charset = _Charset, Data = request.MessageHtml },
                        Text = string.IsNullOrWhiteSpace(request.MessageText)
                            ? null
                            : new Content { Charset = _Charset, Data = request.MessageText },
                    },
                    Headers =
                        request.Headers.Count > 0
                            ?
                            [
                                .. request.Headers.Select(static h => new MessageHeader
                                {
                                    Name = h.Key,
                                    Value = h.Value,
                                }),
                            ]
                            : null,
                },
            },
        };
    }

    private static List<MessageTag>? _MapToEmailTags(SendSingleEmailRequest request)
    {
        return request.Tags.Count > 0
            ? [.. request.Tags.Select(static t => new MessageTag { Name = t.Key, Value = t.Value })]
            : null;
    }

    private static Destination _MapToDestination(SendSingleEmailRequest request)
    {
        return new Destination
        {
            ToAddresses = [.. request.Destination.ToAddresses.Select(_FormatAddress)],
            CcAddresses = [.. request.Destination.CcAddresses.Select(_FormatAddress)],
            BccAddresses = [.. request.Destination.BccAddresses.Select(_FormatAddress)],
        };
    }

    private static string _FormatAddress(EmailRequestAddress address)
    {
        return string.IsNullOrEmpty(address.DisplayName)
            ? address.EmailAddress
            : new MailboxAddress(address.DisplayName, address.EmailAddress).ToString(
                _AddressFormatOptions,
                encode: true
            );
    }

    #endregion
}

internal static partial class AwsSesEmailSenderLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "FailedToSendEmail",
        Level = LogLevel.Error,
        Message = "Failed to send email. HttpStatusCode={HttpStatusCode}, RequestId={RequestId}, MessageId={MessageId}"
    )]
    internal static partial void LogFailedToSendEmail(
        this ILogger logger,
        int httpStatusCode,
        string? requestId,
        string? messageId
    );

    [LoggerMessage(
        EventId = 2,
        EventName = "SesRejectedEmail",
        Level = LogLevel.Error,
        Message = "Amazon SES rejected the email send. ErrorCode={ErrorCode}, HttpStatusCode={HttpStatusCode}, RequestId={RequestId}"
    )]
    internal static partial void LogSesRejectedEmail(
        this ILogger logger,
        string? errorCode,
        int httpStatusCode,
        string? requestId
    );

    [LoggerMessage(
        EventId = 3,
        EventName = "SesSendFailed",
        Level = LogLevel.Error,
        Message = "Failed to send email via Amazon SES. ExceptionType={ExceptionType}"
    )]
    internal static partial void LogSesSendFailed(this ILogger logger, string exceptionType);
}
