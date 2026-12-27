// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Globalization;

namespace Headless.PushNotifications.WebPush.Internal;

/// <summary>
/// Validates a <see cref="PushNotificationRequest"/> and prepares the UTF-8 JSON service-worker payload plus the
/// RFC 8030 delivery headers (<c>TTL</c>, <c>Urgency</c>, and optional <c>Topic</c>).
/// </summary>
internal static class WebPushPayloadWriter
{
    // RFC 8030 Section 5.4: Topic must be at most 32 octets from the URL-safe base64 alphabet.
    private const int _MaxTopicLength = 32;

    public static WebPushPreparedRequest Prepare(PushNotificationRequest request, WebPushOptions options)
    {
        PushNotificationRequestValidation.Validate(request);

        var topic = _ValidateTopic(request.CollapseKey, nameof(request));
        var urgency = _MapUrgency(request.Priority, options.DefaultUrgency);
        var ttl = request.TimeToLive ?? options.DefaultTimeToLive;
        // RFC 8030 TTL: 0 means deliver immediately without buffering (rejected by WNS with 400); only an explicit
        // TimeSpan.Zero emits 0, while positive sub-second durations round up to whole seconds.
        var ttlValue = ttl == TimeSpan.Zero ? 0L : Math.Max(1L, (long)Math.Ceiling(ttl.TotalSeconds));
        var ttlSeconds = ttlValue.ToString(CultureInfo.InvariantCulture);

        var buffer = new ArrayBufferWriter<byte>(256);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            if (!PushNotificationRequestValidation.IsDataOnly(request))
            {
                writer.WriteString("title", request.Title);
                writer.WriteString("body", request.Body);

                if (request.Badge is { } badge)
                {
                    writer.WriteNumber("badge", badge);
                }

                if (request.Sound is not null)
                {
                    writer.WriteString("sound", request.Sound);
                }
            }

            if (request.Data is { Count: > 0 } data)
            {
                writer.WriteStartObject("data");

                foreach (var (key, value) in data)
                {
                    writer.WriteString(key, value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return new WebPushPreparedRequest(buffer.WrittenSpan.ToArray(), ttlSeconds, urgency, topic);
    }

    private static string? _ValidateTopic(string? collapseKey, string paramName)
    {
        if (collapseKey is null)
        {
            return null;
        }

        if (collapseKey.Length is 0 or > _MaxTopicLength)
        {
            throw new ArgumentException(
                "Web Push CollapseKey (RFC 8030 Topic) must be between 1 and 32 URL-safe base64 characters (A-Z, a-z, 0-9, '-', '_').",
                paramName
            );
        }

        foreach (var ch in collapseKey)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_')
            {
                throw new ArgumentException(
                    "Web Push CollapseKey (RFC 8030 Topic) must contain only URL-safe base64 characters (A-Z, a-z, 0-9, '-', '_').",
                    paramName
                );
            }
        }

        return collapseKey;
    }

    private static string _MapUrgency(PushNotificationPriority? priority, WebPushUrgency defaultUrgency)
    {
        return priority switch
        {
            PushNotificationPriority.High => "high",
            PushNotificationPriority.Normal => "normal",
            _ => defaultUrgency switch
            {
                WebPushUrgency.VeryLow => "very-low",
                WebPushUrgency.Low => "low",
                WebPushUrgency.High => "high",
                _ => "normal",
            },
        };
    }
}

internal sealed record WebPushPreparedRequest(
    byte[] PlaintextPayload,
    string TtlSeconds,
    string Urgency,
    string? Topic
);
