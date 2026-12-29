// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.PushNotifications.Apns.Internal;

/// <summary>
/// Calls APNs' channel-management endpoint with the instance's credentials, following Apple's "Sending
/// channel management requests to APNs".
/// </summary>
internal sealed class ApnsBroadcastChannelService(
    IHttpClientFactory httpClientFactory,
    string httpClientName,
    IApnsAuthenticator authenticator,
    IOptionsMonitor<ApnsOptions> optionsMonitor,
    string? optionsName,
    ILogger<ApnsBroadcastChannelService> logger
) : IApnsBroadcastChannelService
{
    private const string _ChannelIdHeader = "apns-channel-id";
    private const string _RequestIdHeader = "apns-request-id";

    // Apple's create body names the channel's push type "LiveActivity", the only value it allows.
    private const string _ChannelPushType = "LiveActivity";

    private static readonly MediaTypeHeaderValue _JsonContentType = new("application/json");

    public async ValueTask<ApnsBroadcastChannel> CreateAsync(
        ApnsChannelStoragePolicy storagePolicy,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsInEnum(storagePolicy);

        var body = _SerializeCreateBody(storagePolicy);

        var answer = await _SendAsync(
                "create",
                HttpMethod.Post,
                "channels",
                channelId: null,
                body,
                HttpStatusCode.Created,
                cancellationToken
            )
            .ConfigureAwait(false);

        _EnsureStatus("create", answer, HttpStatusCode.Created);

        if (string.IsNullOrWhiteSpace(answer.ChannelId))
        {
            throw new ApnsRequestException(
                "APNs created the channel but its answer carried no apns-channel-id header.",
                answer.Status,
                reason: null,
                answer.RequestId
            );
        }

        return new ApnsBroadcastChannel(answer.ChannelId, storagePolicy);
    }

    public async ValueTask<ApnsBroadcastChannel> GetAsync(
        string channelId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(channelId);

        var answer = await _SendAsync(
                "read",
                HttpMethod.Get,
                "channels",
                channelId,
                body: null,
                HttpStatusCode.OK,
                cancellationToken
            )
            .ConfigureAwait(false);

        _EnsureStatus("read", answer, HttpStatusCode.OK);

        using var document = _ParseObjectResponse("read", answer);

        if (
            !document.RootElement.TryGetProperty("message-storage-policy", out var policyElement)
            || policyElement.ValueKind != JsonValueKind.Number
            || !policyElement.TryGetInt32(out var policy)
            || !Enum.IsDefined((ApnsChannelStoragePolicy)policy)
        )
        {
            throw new ApnsRequestException(
                "APNs returned a channel read response with a missing or unsupported message-storage-policy.",
                answer.Status,
                reason: null,
                answer.RequestId
            );
        }

        return new ApnsBroadcastChannel(channelId, (ApnsChannelStoragePolicy)policy);
    }

    public async ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        var answer = await _SendAsync(
                "list",
                HttpMethod.Get,
                "all-channels",
                channelId: null,
                body: null,
                HttpStatusCode.OK,
                cancellationToken
            )
            .ConfigureAwait(false);

        _EnsureStatus("list", answer, HttpStatusCode.OK);

        using var document = _ParseObjectResponse("list", answer);

        if (
            !document.RootElement.TryGetProperty("channels", out var channelsElement)
            || channelsElement.ValueKind != JsonValueKind.Array
        )
        {
            throw new ApnsRequestException(
                "APNs returned a channel list response without a valid channels array.",
                answer.Status,
                reason: null,
                answer.RequestId
            );
        }

        List<string> channels = [];

        foreach (var element in channelsElement.EnumerateArray())
        {
            var channelId = element.ValueKind == JsonValueKind.String ? element.GetString() : null;

            if (string.IsNullOrWhiteSpace(channelId))
            {
                throw new ApnsRequestException(
                    "APNs returned a channel list response containing an invalid channel id entry.",
                    answer.Status,
                    reason: null,
                    answer.RequestId
                );
            }

            channels.Add(channelId);
        }

        return channels;
    }

    public async ValueTask DeleteAsync(string channelId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrWhiteSpace(channelId);

        var answer = await _SendAsync(
                "delete",
                HttpMethod.Delete,
                "channels",
                channelId,
                body: null,
                HttpStatusCode.NoContent,
                cancellationToken
            )
            .ConfigureAwait(false);

        _EnsureStatus("delete", answer, HttpStatusCode.NoContent);
    }

    private async ValueTask<ChannelAnswer> _SendAsync(
        string operation,
        HttpMethod method,
        string resource,
        string? channelId,
        byte[]? body,
        HttpStatusCode expectedStatus,
        CancellationToken cancellationToken
    )
    {
        var options = optionsMonitor.Get(optionsName);
        var client = httpClientFactory.CreateClient(httpClientName);

        // The request carries the bearer provider token in token mode, so cleartext is refused off loopback.
        ApnsPushNotificationService.EnsureSecureEndpoint(client.BaseAddress);

        var requestId = Guid.NewGuid().ToString("D");
        var credential = await authenticator.GetCredentialAsync(options, cancellationToken).ConfigureAwait(false);

        var answer = await _PostAsync(
                client,
                method,
                options.BundleId,
                resource,
                channelId,
                body,
                requestId,
                credential,
                expectedStatus,
                cancellationToken
            )
            .ConfigureAwait(false);

        // The same one-shot renewal as a push: channel requests authenticate with the same provider token.
        if (
            answer.Status == HttpStatusCode.Forbidden
            && string.Equals(answer.Reason, ApnsResponseMapper.ExpiredProviderTokenReason, StringComparison.Ordinal)
            && await authenticator.RenewExpiredAsync(options, credential, cancellationToken).ConfigureAwait(false)
                is { } retryCredential
        )
        {
            logger.LogProviderTokenExpired(credential.Generation, retryCredential.Generation);

            answer = await _PostAsync(
                    client,
                    method,
                    options.BundleId,
                    resource,
                    channelId,
                    body,
                    requestId,
                    retryCredential,
                    expectedStatus,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (answer.Reason is not null && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogChannelRequestRejected(
                operation,
                (int)answer.Status,
                answer.Reason,
                answer.RequestId ?? requestId
            );
        }

        return answer;
    }

    private static async ValueTask<ChannelAnswer> _PostAsync(
        HttpClient client,
        HttpMethod method,
        string bundleId,
        string resource,
        string? channelId,
        byte[]? body,
        string requestId,
        ApnsCredential credential,
        HttpStatusCode expectedStatus,
        CancellationToken cancellationToken
    )
    {
        using var message = new HttpRequestMessage(
            method,
            new Uri($"/1/apps/{Uri.EscapeDataString(bundleId)}/{resource}", UriKind.Relative)
        );

        message.Version = HttpVersion.Version20;
        message.VersionPolicy = HttpVersionPolicy.RequestVersionExact;

        credential.Apply(message);
        message.Headers.TryAddWithoutValidation(_RequestIdHeader, requestId);

        if (channelId is not null)
        {
            message.Headers.TryAddWithoutValidation(_ChannelIdHeader, channelId);
        }

        if (body is not null)
        {
            message.Content = new ByteArrayContent(body) { Headers = { ContentType = _JsonContentType } };
        }

        using var response = await client.SendAsync(message, cancellationToken).ConfigureAwait(false);

        var responseBody = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var answeredRequestId = _Header(response.Headers, _RequestIdHeader) ?? requestId;
        var reason = response.StatusCode == expectedStatus ? null : ApnsResponseMapper.ReadError(responseBody).Reason;

        return new ChannelAnswer(
            response.StatusCode,
            reason,
            _Header(response.Headers, _ChannelIdHeader),
            answeredRequestId,
            responseBody
        );
    }

    private static byte[] _SerializeCreateBody(ApnsChannelStoragePolicy storagePolicy)
    {
        var buffer = new ArrayBufferWriter<byte>(64);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("message-storage-policy", (int)storagePolicy);
            writer.WriteString("push-type", _ChannelPushType);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static JsonDocument _ParseObjectResponse(string operation, ChannelAnswer answer)
    {
        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(answer.Body);
        }
        catch (JsonException)
        {
#pragma warning disable MA0054 // Intentional: ApnsRequestException's structured constructor surfaces status and request id cleanly without echoing raw response bodies.
            throw new ApnsRequestException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"APNs returned a non-JSON body for channel {operation} (HTTP {(int)answer.Status})."
                ),
                answer.Status,
                reason: null,
                answer.RequestId
            );
#pragma warning restore MA0054
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();

            throw new ApnsRequestException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"APNs returned a non-object JSON body for channel {operation} (HTTP {(int)answer.Status})."
                ),
                answer.Status,
                reason: null,
                answer.RequestId
            );
        }

        if (
            document.RootElement.TryGetProperty("reason", out var reasonElement)
            && reasonElement.ValueKind == JsonValueKind.String
            && reasonElement.GetString() is { } reason
            && !string.IsNullOrWhiteSpace(reason)
        )
        {
            document.Dispose();

            throw new ApnsRequestException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"APNs rejected the channel {operation} with HTTP {(int)answer.Status} ({reason})."
                ),
                answer.Status,
                reason,
                answer.RequestId
            );
        }

        return document;
    }

    private static void _EnsureStatus(string operation, ChannelAnswer answer, HttpStatusCode expected)
    {
        if (answer.Status == expected)
        {
            return;
        }

        var reason = answer.Reason ?? "no reason";

        throw new ApnsRequestException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"APNs rejected the channel {operation} with HTTP {(int)answer.Status} ({reason})."
            ),
            answer.Status,
            answer.Reason,
            answer.RequestId
        );
    }

    private static string? _Header(HttpResponseHeaders headers, string name)
    {
        return headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }

    private readonly record struct ChannelAnswer(
        HttpStatusCode Status,
        string? Reason,
        string? ChannelId,
        string? RequestId,
        byte[] Body
    );
}
