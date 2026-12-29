// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization;

namespace Headless.Emails.Resend.Internal;

internal sealed class ResendEmailPayload
{
    [JsonPropertyName("from")]
    public required string From { get; init; }

    [JsonPropertyName("to")]
    public required IReadOnlyList<string> To { get; init; }

    [JsonPropertyName("subject")]
    public required string Subject { get; init; }

    [JsonPropertyName("cc")]
    public IReadOnlyList<string>? Cc { get; init; }

    [JsonPropertyName("bcc")]
    public IReadOnlyList<string>? Bcc { get; init; }

    [JsonPropertyName("reply_to")]
    public IReadOnlyList<string>? ReplyTo { get; init; }

    [JsonPropertyName("html")]
    public string? Html { get; init; }

    [JsonPropertyName("text")]
    public string? Text { get; init; }

    [JsonPropertyName("headers")]
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    [JsonPropertyName("tags")]
    public IReadOnlyList<ResendEmailTagPayload>? Tags { get; init; }

    [JsonPropertyName("attachments")]
    public IReadOnlyList<ResendEmailAttachmentPayload>? Attachments { get; init; }
}

internal sealed class ResendEmailAttachmentPayload
{
    [JsonPropertyName("filename")]
    public required string Filename { get; init; }

    [JsonPropertyName("content")]
    public required string Content { get; init; }

    [JsonPropertyName("content_type")]
    public string? ContentType { get; init; }

    [JsonPropertyName("content_id")]
    public string? ContentId { get; init; }
}

internal sealed class ResendEmailTagPayload
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("value")]
    public required string Value { get; init; }
}

internal sealed class ResendSendEmailResponsePayload
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }
}

internal sealed class ResendBatchEmailResponsePayload
{
    [JsonPropertyName("data")]
    public IReadOnlyList<ResendSendEmailResponsePayload>? Data { get; init; }

    [JsonPropertyName("errors")]
    public IReadOnlyList<ResendBatchEmailErrorPayload>? Errors { get; init; }
}

internal sealed class ResendBatchEmailErrorPayload
{
    [JsonPropertyName("index")]
    public int? Index { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }
}

internal sealed class ResendErrorPayload
{
    [JsonPropertyName("statusCode")]
    public int? StatusCode { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true
)]
[JsonSerializable(typeof(ResendEmailPayload))]
[JsonSerializable(typeof(ResendEmailPayload[]))]
[JsonSerializable(typeof(ResendSendEmailResponsePayload))]
[JsonSerializable(typeof(ResendBatchEmailResponsePayload))]
[JsonSerializable(typeof(ResendErrorPayload))]
internal sealed partial class ResendJsonSerializerContext : JsonSerializerContext;
