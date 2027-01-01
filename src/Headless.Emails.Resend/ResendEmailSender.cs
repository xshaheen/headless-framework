// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Headless.Checks;
using Headless.Emails.Resend.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Headless.Emails.Resend;

/*
 * API Docs
 * https://resend.com/docs/api-reference/emails/send-email
 * https://resend.com/docs/api-reference/emails/send-batch-emails
 */
/// <summary>
/// <see cref="IEmailSender"/> and <see cref="IBatchEmailSender"/> implementation backed by the Resend REST API
/// (<c>POST /emails</c> and <c>POST /emails/batch</c>).
/// </summary>
/// <remarks>
/// Supports <see cref="SendSingleEmailRequest.ReplyTo"/>, <see cref="SendSingleEmailRequest.Headers"/>,
/// <see cref="SendSingleEmailRequest.Tags"/>, <see cref="SendSingleEmailRequest.IdempotencyKey"/> (forwarded as
/// <c>Idempotency-Key</c>), and inline CID attachments (<c>content_id</c>) natively. Batch sends default to
/// Resend's <c>permissive</c> validation mode (<c>x-batch-validation: permissive</c>) for per-item partial success,
/// support opt-in <see cref="EmailBatchValidationMode.Strict"/> mode, and reject batches containing attachments
/// without issuing an HTTP request because Resend's batch endpoint does not support attachments.
/// </remarks>
internal sealed class ResendEmailSender(
    IHttpClientFactory httpClientFactory,
    string httpClientName,
    IOptionsMonitor<ResendEmailOptions> options,
    string? optionsName,
    ILogger<ResendEmailSender> logger,
    TimeProvider? timeProvider = null
) : IEmailSender, IBatchEmailSender
{
    internal const int MaxBatchSize = 100;
    internal const int MaxIdempotencyKeyLength = 256;

    private const string _IdempotencyKeyHeader = "Idempotency-Key";
    private const string _BatchValidationHeader = "x-batch-validation";

    private static readonly FormatOptions _AddressFormatOptions = _CreateAddressFormatOptions();

    private static FormatOptions _CreateAddressFormatOptions()
    {
        var formatOptions = FormatOptions.Default.Clone();
        formatOptions.MaxLineLength = 998;

        return formatOptions;
    }

    public async ValueTask<SendSingleEmailResponse> SendAsync(
        SendSingleEmailRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        if (request.IdempotencyKey is { Length: > MaxIdempotencyKeyLength })
        {
            return SendSingleEmailResponse.Failed(
                $"Resend Idempotency-Key must be at most {MaxIdempotencyKeyLength} characters.",
                EmailFailureKind.MessageRejected
            );
        }

        var settings = options.Get(optionsName);
        var payload = _MapEmailPayload(request);

        using var httpRequest = _CreateRequest(settings, "emails", request.IdempotencyKey);
        httpRequest.Content = JsonContent.Create(payload, ResendJsonSerializerContext.Default.ResendEmailPayload);

        using var httpClient = httpClientFactory.CreateClient(httpClientName);
        HttpResponseMessage httpResponse;

        try
        {
            httpResponse = await httpClient
                .SendAsync(httpRequest, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogResendSendFailed(ex.GetType().Name);

            return SendSingleEmailResponse.FromException(ex, EmailFailureKinds.FromException(ex));
        }

        using (httpResponse)
        {
            if (!httpResponse.IsSuccessStatusCode)
            {
                return await _ReadFailureResponseAsync(httpResponse, cancellationToken).ConfigureAwait(false);
            }

            ResendSendEmailResponsePayload? body;

            try
            {
                body = await httpResponse
                    .Content.ReadFromJsonAsync(
                        ResendJsonSerializerContext.Default.ResendSendEmailResponsePayload,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                logger.LogResendMalformedResponse((int)httpResponse.StatusCode);

                return SendSingleEmailResponse.Failed(
                    "Resend returned a malformed success response.",
                    EmailFailureKind.Unknown
                );
            }

            if (string.IsNullOrWhiteSpace(body?.Id))
            {
                logger.LogResendMalformedResponse((int)httpResponse.StatusCode);

                return SendSingleEmailResponse.Failed(
                    "Resend returned a success response without an email id.",
                    EmailFailureKind.Unknown
                );
            }

            return SendSingleEmailResponse.Succeeded(body.Id);
        }
    }

    public async ValueTask<SendBatchEmailResponse> SendBatchAsync(
        SendBatchEmailRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Emails.Any(static e => e.Attachments.Count > 0))
        {
            return SendBatchEmailResponse.FromAggregate(
                request.Emails.Count,
                SendSingleEmailResponse.Failed(
                    "Resend batch API does not support attachments. Send emails with attachments individually via IEmailSender.SendAsync.",
                    EmailFailureKind.MessageRejected
                )
            );
        }

        var totalCount = request.Emails.Count;
        var chunkCount = (totalCount + MaxBatchSize - 1) / MaxBatchSize;

        if (request.ValidationMode == EmailBatchValidationMode.Strict && totalCount > MaxBatchSize)
        {
            return SendBatchEmailResponse.FromAggregate(
                totalCount,
                SendSingleEmailResponse.Failed(
                    $"Resend strict batch mode supports at most {MaxBatchSize} emails per batch.",
                    EmailFailureKind.MessageRejected
                )
            );
        }

        if (request.IdempotencyKey is { } baseKey)
        {
            var maxDerivedLength =
                chunkCount == 1
                    ? baseKey.Length
                    : baseKey.Length + 1 + (chunkCount - 1).ToString(CultureInfo.InvariantCulture).Length;

            if (maxDerivedLength > MaxIdempotencyKeyLength)
            {
                return SendBatchEmailResponse.FromAggregate(
                    totalCount,
                    SendSingleEmailResponse.Failed(
                        $"Resend Idempotency-Key must be at most {MaxIdempotencyKeyLength} characters.",
                        EmailFailureKind.MessageRejected
                    )
                );
            }
        }

        var settings = options.Get(optionsName);
        var validationHeader = request.ValidationMode == EmailBatchValidationMode.Strict ? "strict" : "permissive";
        var allResults = new SendSingleEmailResponse[totalCount];

        using var httpClient = httpClientFactory.CreateClient(httpClientName);

        for (var chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var offset = chunkIndex * MaxBatchSize;
            var count = Math.Min(MaxBatchSize, totalCount - offset);
            var chunkPayloads = new ResendEmailPayload[count];

            for (var i = 0; i < count; i++)
            {
                chunkPayloads[i] = _MapEmailPayload(request.Emails[offset + i]);
            }

            var chunkIdempotencyKey = request.IdempotencyKey is { } key
                ? chunkCount == 1
                    ? key
                    : string.Create(CultureInfo.InvariantCulture, $"{key}:{chunkIndex}")
                : null;

            using var httpRequest = _CreateRequest(settings, "emails/batch", chunkIdempotencyKey);
            httpRequest.Headers.TryAddWithoutValidation(_BatchValidationHeader, validationHeader);
            httpRequest.Content = JsonContent.Create(
                chunkPayloads,
                ResendJsonSerializerContext.Default.ResendEmailPayloadArray
            );

            HttpResponseMessage httpResponse;

            try
            {
                httpResponse = await httpClient
                    .SendAsync(httpRequest, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogResendSendFailed(ex.GetType().Name);
                var failure = SendSingleEmailResponse.FromException(ex, EmailFailureKinds.FromException(ex));
                Array.Fill(allResults, failure, offset, count);

                continue;
            }

            using (httpResponse)
            {
                if (!httpResponse.IsSuccessStatusCode)
                {
                    var failure = await _ReadFailureResponseAsync(httpResponse, cancellationToken)
                        .ConfigureAwait(false);

                    if (failure.FailureKind == EmailFailureKind.AuthFailure)
                    {
                        Array.Fill(allResults, failure, offset, totalCount - offset);

                        break;
                    }

                    Array.Fill(allResults, failure, offset, count);

                    continue;
                }

                ResendBatchEmailResponsePayload? body;

                try
                {
                    body = await httpResponse
                        .Content.ReadFromJsonAsync(
                            ResendJsonSerializerContext.Default.ResendBatchEmailResponsePayload,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    logger.LogResendMalformedResponse((int)httpResponse.StatusCode);
                    var failure = SendSingleEmailResponse.Failed(
                        "Resend returned a malformed batch response.",
                        EmailFailureKind.Unknown
                    );
                    Array.Fill(allResults, failure, offset, count);

                    continue;
                }

                _MapBatchChunkResults(body, allResults, offset, count);
            }
        }

        return SendBatchEmailResponse.FromResults(allResults);
    }

    private static void _MapBatchChunkResults(
        ResendBatchEmailResponsePayload? body,
        SendSingleEmailResponse[] destination,
        int offset,
        int count
    )
    {
        if (body is null)
        {
            var failure = SendSingleEmailResponse.Failed(
                "Resend returned an empty batch response.",
                EmailFailureKind.Unknown
            );
            Array.Fill(destination, failure, offset, count);

            return;
        }

        Dictionary<int, string>? errorByIndex = null;

        if (body.Errors is { Count: > 0 } errors)
        {
            errorByIndex = [with(errors.Count)];

            foreach (var error in errors)
            {
                if (error?.Index is not { } index || index < 0 || index >= count)
                {
                    var malformed = SendSingleEmailResponse.Failed(
                        "Resend batch response contained a missing or out-of-range error index.",
                        EmailFailureKind.Unknown
                    );
                    Array.Fill(destination, malformed, offset, count);

                    return;
                }

                var message = string.IsNullOrWhiteSpace(error.Message)
                    ? "Resend rejected this email in the batch."
                    : error.Message;

                if (!errorByIndex.TryAdd(index, message))
                {
                    var duplicate = SendSingleEmailResponse.Failed(
                        "Resend batch response contained duplicate error indices.",
                        EmailFailureKind.Unknown
                    );
                    Array.Fill(destination, duplicate, offset, count);

                    return;
                }
            }
        }

        var data = body.Data;
        var expectedDataCount = count - (errorByIndex?.Count ?? 0);

        if (data is not null && data.Count > expectedDataCount)
        {
            var misaligned = SendSingleEmailResponse.Failed(
                "Resend batch response returned more data entries than non-error items.",
                EmailFailureKind.Unknown
            );
            Array.Fill(destination, misaligned, offset, count);

            return;
        }

        var dataIndex = 0;

        for (var i = 0; i < count; i++)
        {
            if (errorByIndex is not null && errorByIndex.TryGetValue(i, out var errorMessage))
            {
                destination[offset + i] = SendSingleEmailResponse.Failed(
                    errorMessage,
                    EmailFailureKind.MessageRejected
                );

                continue;
            }

            if (data is not null && dataIndex < data.Count)
            {
                var item = data[dataIndex++];

                destination[offset + i] = !string.IsNullOrWhiteSpace(item?.Id)
                    ? SendSingleEmailResponse.Succeeded(item.Id)
                    : SendSingleEmailResponse.Failed(
                        "Resend batch response omitted an email id.",
                        EmailFailureKind.Unknown
                    );
            }
            else
            {
                destination[offset + i] = SendSingleEmailResponse.Failed(
                    "Resend batch response omitted an email id.",
                    EmailFailureKind.Unknown
                );
            }
        }
    }

    private async Task<SendSingleEmailResponse> _ReadFailureResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        ResendErrorPayload? error = null;

        try
        {
            error = await response
                .Content.ReadFromJsonAsync(ResendJsonSerializerContext.Default.ResendErrorPayload, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Non-JSON error body (for example an upstream proxy HTML error page): fall back to status classification.
        }

        var statusCode = response.StatusCode;
        var failureKind = _ClassifyError(statusCode, error?.Name);
        var retryAfter = _ExtractRetryAfter(response, failureKind, timeProvider);

        logger.LogResendRequestRejected((int)statusCode, error?.Name);

        var message = !string.IsNullOrWhiteSpace(error?.Message)
            ? error.Message
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Resend API request failed with HTTP {(int)statusCode} ({statusCode})."
            );

        return SendSingleEmailResponse.Failed(message, failureKind, retryAfter, error?.Name);
    }

    private static TimeSpan? _ExtractRetryAfter(
        HttpResponseMessage response,
        EmailFailureKind failureKind,
        TimeProvider? timeProvider
    )
    {
        if (EmailRetryAfterParser.Parse(response.Headers.RetryAfter, timeProvider) is { } retryAfter)
        {
            return retryAfter;
        }

        if (
            failureKind == EmailFailureKind.RateLimited
            && response.Headers.TryGetValues("ratelimit-reset", out var resetValues)
        )
        {
            return EmailRetryAfterParser.ParseSeconds(resetValues.FirstOrDefault());
        }

        return null;
    }

    private static EmailFailureKind _ClassifyError(HttpStatusCode statusCode, string? errorName)
    {
        if (errorName is not null)
        {
            var byName = errorName switch
            {
                "rate_limit_exceeded" => EmailFailureKind.RateLimited,
                "daily_quota_exceeded" or "monthly_quota_exceeded" => EmailFailureKind.QuotaExceeded,
                "missing_api_key" or "invalid_api_key" or "restricted_api_key" or "invalid_access" =>
                    EmailFailureKind.AuthFailure,
                "service_unavailable" or "dns_lookup_failed" or "concurrent_idempotent_requests" =>
                    EmailFailureKind.Transient,
                "validation_error"
                or "missing_required_field"
                or "invalid_from_address"
                or "invalid_attachment"
                or "invalid_parameter"
                or "invalid_idempotency_key"
                or "invalid_idempotent_request"
                or "security_error" => EmailFailureKind.MessageRejected,
                _ => (EmailFailureKind?)null,
            };

            if (byName.HasValue)
            {
                return byName.Value;
            }
        }

        return statusCode switch
        {
            HttpStatusCode.TooManyRequests => EmailFailureKind.RateLimited,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => EmailFailureKind.AuthFailure,
            HttpStatusCode.ServiceUnavailable => EmailFailureKind.Transient,
            HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity =>
                EmailFailureKind.MessageRejected,
            _ => EmailFailureKind.Unknown,
        };
    }

    private static HttpRequestMessage _CreateRequest(
        ResendEmailOptions settings,
        string relativePath,
        string? idempotencyKey
    )
    {
        var baseUri = settings.BaseUrl.EndsWith('/', StringComparison.Ordinal)
            ? settings.BaseUrl
            : $"{settings.BaseUrl}/";
        var uri = new Uri(new Uri(baseUri, UriKind.Absolute), relativePath);

        var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (idempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation(_IdempotencyKeyHeader, idempotencyKey);
        }

        return request;
    }

    private static ResendEmailPayload _MapEmailPayload(SendSingleEmailRequest request)
    {
        return new ResendEmailPayload
        {
            From = _FormatAddress(request.From),
            To = [.. request.Destination.ToAddresses.Select(_FormatAddress)],
            Cc =
                request.Destination.CcAddresses.Count > 0
                    ? [.. request.Destination.CcAddresses.Select(_FormatAddress)]
                    : null,
            Bcc =
                request.Destination.BccAddresses.Count > 0
                    ? [.. request.Destination.BccAddresses.Select(_FormatAddress)]
                    : null,
            ReplyTo = request.ReplyTo.Count > 0 ? [.. request.ReplyTo.Select(_FormatAddress)] : null,
            Subject = request.Subject,
            Html = string.IsNullOrWhiteSpace(request.MessageHtml) ? null : request.MessageHtml,
            Text = string.IsNullOrWhiteSpace(request.MessageText) ? null : request.MessageText,
            Headers = request.Headers.Count > 0 ? request.Headers : null,
            Tags =
                request.Tags.Count > 0
                    ? [.. request.Tags.Select(static t => new ResendEmailTagPayload { Name = t.Key, Value = t.Value })]
                    : null,
            Attachments = request.Attachments.Count > 0 ? [.. request.Attachments.Select(_MapAttachment)] : null,
        };
    }

    private static ResendEmailAttachmentPayload _MapAttachment(EmailRequestAttachment attachment)
    {
        return new ResendEmailAttachmentPayload
        {
            Filename = attachment.Name,
            Content = Convert.ToBase64String(attachment.File.Span),
            ContentType = attachment.ContentType is { Length: > 0 } explicitType ? explicitType : null,
            ContentId = EmailAttachmentContentId.Normalize(attachment.ContentId),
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
}

internal static partial class ResendEmailSenderLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        EventName = "ResendRequestRejected",
        Level = LogLevel.Error,
        Message = "Resend rejected the email request. HttpStatusCode={HttpStatusCode}, ErrorName={ErrorName}"
    )]
    internal static partial void LogResendRequestRejected(this ILogger logger, int httpStatusCode, string? errorName);

    [LoggerMessage(
        EventId = 2,
        EventName = "ResendSendFailed",
        Level = LogLevel.Error,
        Message = "Failed to send email via Resend. ExceptionType={ExceptionType}"
    )]
    internal static partial void LogResendSendFailed(this ILogger logger, string exceptionType);

    [LoggerMessage(
        EventId = 3,
        EventName = "ResendMalformedResponse",
        Level = LogLevel.Error,
        Message = "Resend returned a malformed success response. HttpStatusCode={HttpStatusCode}"
    )]
    internal static partial void LogResendMalformedResponse(this ILogger logger, int httpStatusCode);
}
