// Copyright (c) Mahmoud Shaheen. All rights reserved.

using StackExchange.Redis;

namespace Headless.Messaging.Redis;

internal static class RedisMessage
{
    private const string _Headers = "headers";
    private const string _Body = "body";
    private static readonly JsonSerializerOptions _JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly long _MaxUnixMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    public static NameValueEntry[] AsStreamEntries(this TransportMessage message)
    {
        return
        [
            new NameValueEntry(_Headers, _ToJson(message.Headers)),
            // Raw bytes: a stream field is binary-safe, so base64 inside JSON only cost a third more space and a decode.
            new NameValueEntry(_Body, message.Body),
        ];
    }

    /// <summary>
    /// Encodes a reply as one pub/sub payload: a JSON object holding the headers and the body, which a stream entry
    /// would hold as two fields.
    /// </summary>
    public static byte[] AsReplyPayload(this TransportMessage reply)
    {
        return JsonSerializer.SerializeToUtf8Bytes(
            new RedisReplyPayload(reply.Headers, reply.Body.ToArray()),
            _JsonOptions
        );
    }

    /// <summary>Decodes a payload written by <see cref="AsReplyPayload"/>.</summary>
    /// <exception cref="JsonException">The payload is not a reply payload.</exception>
    public static TransportMessage CreateReply(ReadOnlySpan<byte> payload)
    {
        var decoded = JsonSerializer.Deserialize<RedisReplyPayload>(payload, _JsonOptions)
            ?? throw new JsonException("The Redis reply payload is null.");

        if (decoded.Headers is null)
        {
            throw new JsonException("The Redis reply payload has no headers.");
        }

        return new TransportMessage(
            new Dictionary<string, string?>(decoded.Headers, StringComparer.Ordinal),
            decoded.Body
        );
    }

    /// <summary>Reads the <c>headers</c> and <c>body</c> fields of a stream entry.</summary>
    /// <param name="streamEntry">The entry read from the stream.</param>
    /// <param name="headersOptional">
    /// Whether the entry may omit the <c>headers</c> field, as an entry a foreign producer wrote to a raw route does.
    /// An absent field then reads as no headers; a present one must still be a JSON object of strings.
    /// </param>
    /// <exception cref="MessageDeserializationException">
    /// The headers field is required and absent or empty, or is not a JSON object of strings, or the entry has no body
    /// field.
    /// </exception>
    public static TransportMessage Create(StreamEntry streamEntry, bool headersOptional = false)
    {
        Dictionary<string, string?> headers;

        // An entry written by AsStreamEntries carries exactly two fields; a per-entry ToDictionary allocated a
        // Dictionary (plus boxing) just to look them up by name.
        RedisValue headersRaw = RedisValue.Null;
        RedisValue bodyRaw = RedisValue.Null;

        foreach (var field in streamEntry.Values)
        {
            if (field.Name == _Headers)
            {
                headersRaw = field.Value;
            }
            else if (field.Name == _Body)
            {
                bodyRaw = field.Value;
            }
        }

        var entryId = streamEntry.Id.ToString();

        if (headersRaw.IsNullOrEmpty && !headersOptional)
        {
            throw new MessageDeserializationException($"Redis entry [{entryId}] is missing message headers.");
        }

        if (bodyRaw.IsNull)
        {
            throw new MessageDeserializationException($"Redis entry [{entryId}] is missing message body.");
        }

        if (headersRaw.IsNullOrEmpty)
        {
            headers = [with(StringComparer.Ordinal)];
        }
        else
        {
            try
            {
                // Parsed from the UTF-8 bytes Redis returned, not a decoded string: this runs once per consumed entry.
                headers = JsonSerializer.Deserialize<Dictionary<string, string?>>(
                    ((ReadOnlyMemory<byte>)headersRaw).Span,
                    _JsonOptions
                ) ?? throw new JsonException("The Redis headers field is JSON null.");
            }
            catch (Exception ex)
            {
                throw InvalidHeaders(entryId, ex);
            }
        }

        return new TransportMessage(headers, (ReadOnlyMemory<byte>)bodyRaw);
    }

    /// <summary>The failure for an entry whose headers do not parse or do not form a valid Messaging envelope.</summary>
    public static MessageDeserializationException InvalidHeaders(string entryId, Exception reason) =>
        new($"Redis entry [{entryId}] has headers that are not a valid Messaging envelope.", reason);

    /// <summary>
    /// Reads the time the server stored an entry from its id, <c>&lt;milliseconds&gt;-&lt;sequence&gt;</c>, or
    /// <see langword="null"/> when the producer chose an id that does not carry one.
    /// </summary>
    public static DateTimeOffset? StoredAt(string entryId)
    {
        var dash = entryId.IndexOf('-', StringComparison.Ordinal);
        var milliseconds = dash < 0 ? entryId.AsSpan() : entryId.AsSpan(0, dash);

        if (
            !long.TryParse(milliseconds, NumberStyles.None, CultureInfo.InvariantCulture, out var unixMilliseconds)
            || unixMilliseconds > _MaxUnixMilliseconds
        )
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds);
    }

    private static RedisValue _ToJson(object? obj)
    {
        if (obj == null)
        {
            return RedisValue.Null;
        }

        // UTF-8 bytes are what the stream field stores, so serializing straight to them skips the UTF-16
        // string and its transcode back to UTF-8 on write.
        return JsonSerializer.SerializeToUtf8Bytes(obj, _JsonOptions);
    }
}

internal sealed record RedisReplyPayload(IDictionary<string, string?>? Headers, byte[]? Body);
