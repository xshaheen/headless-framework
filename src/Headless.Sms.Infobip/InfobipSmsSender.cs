// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Infobip.Api.Client.Api;
using Infobip.Api.Client.Client;
using Infobip.Api.Client.Client.Json;
using Infobip.Api.Client.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Sms.Infobip;

internal sealed class InfobipSmsSender(
    IHttpClientFactory httpClientFactory,
    string httpClientName,
    IOptionsMonitor<InfobipSmsOptions> optionsMonitor,
    string? optionsName,
    ILogger<InfobipSmsSender> logger
) : ISmsSender, IBulkSmsSender
{
    // Snapshot for this instance's options name — never CurrentValue, which binds the default options and
    // would bleed configuration across keyed instances.
    private readonly InfobipSmsOptions _options = optionsMonitor.Get(optionsName);

    // Initialized once per sender instance to avoid re-constructing the generated client Configuration
    // on every send operation.
    private readonly Configuration _configuration = new()
    {
        BaseUri = new Uri(optionsMonitor.Get(optionsName).BasePath, UriKind.Absolute),
        ApiKey = optionsMonitor.Get(optionsName).ApiKey,
    };

    public async ValueTask<SendSingleSmsResponse> SendAsync(
        SendSingleSmsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Destination);
        Argument.IsNotEmpty(request.Text);

        var destination = new SmsDestination(
            to: request.Destination.ToString(hasPlusPrefix: false),
            messageId: request.MessageId
        );

        try
        {
            var smsResponse = await _SendAsync([destination], request.Text, cancellationToken).ConfigureAwait(false);

            // A single send returns one message entry; honor its per-recipient status so a rejection delivered
            // inside a 200 response is reported as a failure (matching the bulk path) instead of a blanket
            // success. The success id stays the bulk id, as documented. A missing breakdown means the request
            // was accepted, but a present breakdown whose count is not exactly one cannot be attributed — do
            // not fabricate success for it (same rule as the bulk count-mismatch path).
            var messages = smsResponse.Messages;

            if (messages is { Count: not 1 })
            {
                return SendSingleSmsResponse.Failed(
                    $"Infobip returned {messages.Count} message result(s) for 1 recipient(s)",
                    SmsFailureKind.Unknown
                );
            }

            var message = messages?[0];

            if (message is null || _IsAccepted(message.Status))
            {
                logger.LogSmsSentSuccessfully(destinationCount: 1);

                return SendSingleSmsResponse.Succeeded(smsResponse.BulkId);
            }

            return _MapMessageResponse(message);
        }
        catch (ApiException e)
        {
            // Log only the status/error code — the raw ApiException message includes the API error payload.
            logger.LogSmsSendFailed(destinationCount: 1, e.ErrorCode);

            return _ToFailure(e);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogSmsSendException(destinationCount: 1, e.GetType().Name);

            return SendSingleSmsResponse.FromException(e, SmsFailureKinds.FromException(e));
        }
    }

    public async ValueTask<SendBulkSmsResponse> SendBulkAsync(
        SendBulkSmsRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(request.Destinations);
        Argument.IsNotEmpty(request.Destinations);
        Argument.IsNotEmpty(request.Text);

        foreach (var destination in request.Destinations)
        {
            Argument.IsNotNull(destination, paramName: nameof(request));
        }

        var destinations = request
            .Destinations.Select(
                (item, index) =>
                {
                    var messageId = request.MessageId is null
                        ? null
                        : request.MessageId + (index + 1).ToString(CultureInfo.InvariantCulture);

                    return new SmsDestination(to: item.ToString(hasPlusPrefix: false), messageId: messageId);
                }
            )
            .ToList();

        try
        {
            var smsResponse = await _SendAsync(destinations, request.Text, cancellationToken).ConfigureAwait(false);
            logger.LogSmsSentSuccessfully(request.Destinations.Count);

            return _MapBulkResponse(request.Destinations, smsResponse);
        }
        catch (ApiException e)
        {
            logger.LogSmsSendFailed(request.Destinations.Count, e.ErrorCode);

            return SendBulkSmsResponse.FromAggregate(request.Destinations, _ToFailure(e));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogSmsSendException(request.Destinations.Count, e.GetType().Name);

            return SendBulkSmsResponse.FromAggregate(
                request.Destinations,
                SendSingleSmsResponse.FromException(e, SmsFailureKinds.FromException(e))
            );
        }
    }

    private async Task<SmsResponse> _SendAsync(
        List<SmsDestination> destinations,
        string text,
        CancellationToken cancellationToken
    )
    {
        var smsMessage = new SmsMessage(destinations, new SmsMessageContent(new SmsTextContent(text)), _options.Sender);
        var smsRequest = new SmsRequest([smsMessage]);

        using var httpClient = httpClientFactory.CreateClient(httpClientName);
        using var smsApi = new SmsApi(_configuration, httpClient, JsonSerializerType.SystemTextJson);

        return await smsApi.SendSmsMessagesAsync(smsRequest, cancellationToken).ConfigureAwait(false);
    }

    // Infobip returns one entry per recipient (in request order) carrying its own message id and status.
    // When that detail is present we map it per recipient; otherwise we fall back to the bulk id.
    private static SendBulkSmsResponse _MapBulkResponse(
        IReadOnlyList<SmsRequestDestination> destinations,
        SmsResponse response
    )
    {
        var messages = response.Messages;

        if (messages is null)
        {
            // A 200 with a bulk id but no per-recipient breakdown: the batch was accepted, so mirror the
            // aggregate success to every recipient.
            return SendBulkSmsResponse.FromAggregate(
                destinations,
                SendSingleSmsResponse.Succeeded(response.BulkId),
                response.BulkId
            );
        }

        if (messages.Count != destinations.Count)
        {
            // The provider returned a per-recipient breakdown whose count does not match the request, so
            // positional mapping is unsafe. Do not fabricate success: report the outcome as Unknown for every
            // recipient so callers can retry or investigate rather than treat unconfirmed sends as accepted.
            return SendBulkSmsResponse.FromAggregate(
                destinations,
                SendSingleSmsResponse.Failed(
                    $"Infobip returned {messages.Count} message result(s) for {destinations.Count} recipient(s)",
                    SmsFailureKind.Unknown
                ),
                response.BulkId
            );
        }

        var results = new List<SmsRecipientResult>(destinations.Count);

        for (var i = 0; i < destinations.Count; i++)
        {
            results.Add(new SmsRecipientResult(destinations[i], _MapMessageResponse(messages[i])));
        }

        return SendBulkSmsResponse.FromResults(results, response.BulkId);
    }

    // Infobip's PENDING/ACCEPTED/DELIVERED groups mean the message was taken for delivery; everything else is
    // a rejection the caller should treat as a failed send.
    private static bool _IsAccepted(SmsMessageStatus? status)
    {
        return status?.GroupName
            is MessageGeneralStatus.Accepted
                or MessageGeneralStatus.Pending
                or MessageGeneralStatus.Delivered;
    }

    private static SendSingleSmsResponse _MapMessageResponse(SmsResponseDetails message)
    {
        if (_IsAccepted(message.Status))
        {
            return SendSingleSmsResponse.Succeeded(message.MessageId);
        }

        var status = message.Status;
        var failure = string.IsNullOrWhiteSpace(status?.Description)
            ? $"Infobip message status {status?.Name ?? status?.GroupName?.ToString() ?? "unknown"}"
            : status.Description;

        return SendSingleSmsResponse.Failed(failure, _MapMessageFailureKind(status), status?.Name);
    }

    // Infobip's only reliably-typed failure signal is the delivery group (MessageGeneralStatus); the specific
    // status name is a free-form string, so classify by group rather than parsing names. A rejected,
    // undeliverable, or expired message is reported as InvalidRecipient (the framework's kind for a recipient
    // "rejected by the provider"); any other non-accepted status is Unknown. The raw provider status text is
    // preserved in FailureError for callers that need the specific reason.
    private static SmsFailureKind _MapMessageFailureKind(SmsMessageStatus? status)
    {
        return status?.GroupName switch
        {
            MessageGeneralStatus.Undeliverable or MessageGeneralStatus.Expired or MessageGeneralStatus.Rejected =>
                SmsFailureKind.InvalidRecipient,
            _ => SmsFailureKind.Unknown,
        };
    }

    private static SendSingleSmsResponse _ToFailure(ApiException exception)
    {
        FormattableString error = $"ErrorCode: {exception.ErrorCode} {exception.Message}";

        return SendSingleSmsResponse.Failed(
            error.ToInvariantString(),
            failureCode: exception.ErrorCode.ToString(CultureInfo.InvariantCulture)
        );
    }
}
