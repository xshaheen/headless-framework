// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Headless.Checks;
using Headless.PushNotifications.WebPush.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace Headless.PushNotifications.WebPush;

/// <summary>
/// Standard Web Push (RFC 8030, RFC 8291, RFC 8292) implementation of <see cref="IPushNotificationService"/>.
/// </summary>
/// <remarks>
/// Per-device delivery outcomes never throw: HTTP rejections, transport faults left after retries, and resilience
/// rejections all return <see cref="PushNotificationResponseStatus.Failure"/> (or
/// <see cref="PushNotificationResponseStatus.Unregistered"/> for HTTP 404 and 410). Only invalid input and caller
/// cancellation throw. Subscription endpoints and keys are never written to logs or telemetry.
/// </remarks>
internal sealed class WebPushNotificationService(
    IHttpClientFactory httpClientFactory,
    string httpClientName,
    IOptionsMonitor<WebPushOptions> optionsMonitor,
    string? optionsName,
    TimeProvider timeProvider,
    ILogger<WebPushNotificationService> logger
) : IPushNotificationService, IDisposable
{
    private static readonly MediaTypeHeaderValue _OctetStreamContentType = new("application/octet-stream");
    private readonly WebPushVapidTokenGenerator _vapidTokenGenerator = new(timeProvider);
    private volatile bool _disposed;

    public async ValueTask<PushNotificationResponse> SendToDeviceAsync(
        string clientIdentifier,
        PushNotificationRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);

        var subscription = WebPushSubscription.Parse(clientIdentifier, nameof(clientIdentifier));
        var options = optionsMonitor.Get(optionsName);
        var prepared = WebPushPayloadWriter.Prepare(request, options);
        var client = httpClientFactory.CreateClient(httpClientName);

        return await _SendAsync(client, options, clientIdentifier, subscription, prepared, cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<BatchPushNotificationResponse> SendMulticastAsync(
        IReadOnlyList<string> clientIdentifiers,
        PushNotificationRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        Argument.IsNotNullOrEmpty(clientIdentifiers);

        // Validate every subscription before the first network call so one invalid entry never causes a partial send.
        var subscriptions = new WebPushSubscription[clientIdentifiers.Count];

        for (var i = 0; i < clientIdentifiers.Count; i++)
        {
            subscriptions[i] = WebPushSubscription.Parse(clientIdentifiers[i], nameof(clientIdentifiers));
        }

        var options = optionsMonitor.Get(optionsName);
        var prepared = WebPushPayloadWriter.Prepare(request, options);
        var client = httpClientFactory.CreateClient(httpClientName);
        var responses = new PushNotificationResponse[clientIdentifiers.Count];

        await Parallel
            .ForAsync(
                0,
                clientIdentifiers.Count,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = options.MaxConcurrency,
                    CancellationToken = cancellationToken,
                },
                async (index, token) =>
                    responses[index] = await _SendAsync(
                            client,
                            options,
                            clientIdentifiers[index],
                            subscriptions[index],
                            prepared,
                            token
                        )
                        .ConfigureAwait(false)
            )
            .ConfigureAwait(false);

        var successCount = responses.Count(static r => r.IsSucceeded());

        return new BatchPushNotificationResponse
        {
            SuccessCount = successCount,
            FailureCount = responses.Length - successCount,
            Responses = responses,
        };
    }

    public void Dispose()
    {
        _disposed = true;
        _vapidTokenGenerator.Dispose();
    }

    private async ValueTask<PushNotificationResponse> _SendAsync(
        HttpClient client,
        WebPushOptions options,
        string clientIdentifier,
        WebPushSubscription subscription,
        WebPushPreparedRequest prepared,
        CancellationToken cancellationToken
    )
    {
        using var activity = WebPushDiagnostics.Start("webpush.send");
        activity?.SetTag(WebPushTags.Urgency, prepared.Urgency);

        var startedAt = timeProvider.GetTimestamp();
        PushNotificationResponse response;
        int? statusCode = null;

        try
        {
            var encryptedPayload = WebPushPayloadEncryptor.Encrypt(prepared.PlaintextPayload, subscription);
            var authorization = _vapidTokenGenerator.GetAuthorizationHeader(subscription.Audience, options);

            using var message = _CreateRequestMessage(subscription.Endpoint, encryptedPayload, authorization, prepared);
            // Read only the status/headers: Web Push responses have no body we use, and buffering an unused body
            // could fail an already-accepted 201 or 410 or allocate unbounded memory across concurrent sends.
            using var httpResponse = await client
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            statusCode = (int)httpResponse.StatusCode;
            response = _MapHttpResponse(clientIdentifier, httpResponse);

            if (response.IsUnregistered() && logger.IsEnabled(LogLevel.Information))
            {
                logger.LogSubscriptionUnregistered(statusCode.Value);
            }
            else if (response.IsFailed() && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogNotificationRejected(statusCode.Value);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (WebPushEndpointBlockedException e)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogEndpointBlocked();
            }

            response = PushNotificationResponse.Failed(clientIdentifier, e.Message, PushFailureKind.InvalidPayload);
        }
        catch (Exception e)
        {
            // Never log the exception message or inner exception text directly: transport exceptions can carry
            // the push endpoint URL, which is a capability URL.
            var errorKind = _DescribeExceptionSafely(e);

            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogSendFailed(errorKind);
            }

            response = PushNotificationResponse.Failed(clientIdentifier, errorKind, PushFailureKinds.FromException(e));
        }

        if (response.IsSucceeded())
        {
            activity?.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            activity?.SetStatus(ActivityStatusCode.Error, response.FailureError);
        }

        activity?.SetTag(WebPushTags.Outcome, WebPushMetrics.OutcomeTag(response.Status));

        if (statusCode is { } code)
        {
            activity?.SetTag(WebPushTags.StatusCode, code);
        }

        if (WebPushMetrics.AnyEnabled)
        {
            WebPushMetrics.RecordSend(response.Status, prepared.Urgency, statusCode);
            WebPushMetrics.RecordSendDuration(timeProvider.GetElapsedTime(startedAt), prepared.Urgency);
        }

        return response;
    }

    private static HttpRequestMessage _CreateRequestMessage(
        Uri endpoint,
        byte[] encryptedPayload,
        string authorization,
        WebPushPreparedRequest prepared
    )
    {
        var message = new HttpRequestMessage(HttpMethod.Post, endpoint);
        message.Headers.TryAddWithoutValidation("Authorization", authorization);
        message.Headers.TryAddWithoutValidation("TTL", prepared.TtlSeconds);
        message.Headers.TryAddWithoutValidation("Urgency", prepared.Urgency);

        if (prepared.Topic is not null)
        {
            message.Headers.TryAddWithoutValidation("Topic", prepared.Topic);
        }

        var content = new ByteArrayContent(encryptedPayload);
        content.Headers.ContentType = _OctetStreamContentType;
        content.Headers.ContentEncoding.Add("aes128gcm");
        message.Content = content;

        return message;
    }

    private static PushNotificationResponse _MapHttpResponse(string clientIdentifier, HttpResponseMessage httpResponse)
    {
        var status = httpResponse.StatusCode;
        var code = (int)status;

        if (code is >= 200 and <= 299)
        {
            // Generated per send rather than echoing the push service's Location URI, which RFC 8030 defines as a
            // capability URL for the queued message resource.
            return PushNotificationResponse.Succeeded(clientIdentifier, Guid.CreateVersion7().ToString("D"));
        }

        // RFC 8030 push services report the outcome by HTTP status alone, so the status is the provider's code.
        var failureCode = code.ToString(CultureInfo.InvariantCulture);

        if (status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return PushNotificationResponse.Unregistered(clientIdentifier, failureCode);
        }

        var failureKind = status switch
        {
            HttpStatusCode.TooManyRequests => PushFailureKind.RateLimited,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => PushFailureKind.AuthFailure,
            HttpStatusCode.RequestTimeout => PushFailureKind.Transient,
            _ when code >= 500 => PushFailureKind.Transient,
            _ when code is >= 400 and < 500 => PushFailureKind.InvalidPayload,
            _ => PushFailureKind.Unknown,
        };

        return PushNotificationResponse.Failed(
            clientIdentifier,
            string.Create(CultureInfo.InvariantCulture, $"Web Push service rejected the request (HTTP {code})"),
            failureKind,
            failureCode,
            failureKind is PushFailureKind.RateLimited or PushFailureKind.Transient
                ? SetupWebPushNotifications.GetRetryAfter(httpResponse)
                : null
        );
    }

    private static string _DescribeExceptionSafely(Exception exception)
    {
        return exception switch
        {
            HttpRequestException httpEx => $"HttpRequestException ({httpEx.HttpRequestError})",
            TimeoutRejectedException => "TimeoutRejectedException: The Web Push request timed out.",
            TaskCanceledException => "TaskCanceledException: The Web Push request timed out.",
            BrokenCircuitException => "BrokenCircuitException: The Web Push circuit breaker is open.",
            RateLimiterRejectedException =>
                "RateLimiterRejectedException: The Web Push rate limiter rejected the request.",
            _ => exception.GetType().Name,
        };
    }
}
