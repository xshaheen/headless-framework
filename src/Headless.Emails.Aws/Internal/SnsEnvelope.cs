// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using System.Text.Json.Serialization;
using Headless.Emails.Aws.Tracking;

namespace Headless.Emails.Aws.Internal;

/// <summary>The JSON document Amazon SNS posts to an HTTPS subscriber when raw message delivery is off.</summary>
/// <remarks>https://docs.aws.amazon.com/sns/latest/dg/sns-verify-signature-of-message.html</remarks>
internal sealed class SnsEnvelope
{
    public const string NotificationType = "Notification";
    public const string SubscriptionConfirmationType = "SubscriptionConfirmation";
    public const string UnsubscribeConfirmationType = "UnsubscribeConfirmation";

    [JsonPropertyName("Type")]
    public string? Type { get; init; }

    [JsonPropertyName("MessageId")]
    public string? MessageId { get; init; }

    [JsonPropertyName("Token")]
    public string? Token { get; init; }

    [JsonPropertyName("TopicArn")]
    public string? TopicArn { get; init; }

    [JsonPropertyName("Subject")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subject { get; init; }

    [JsonPropertyName("Message")]
    public string? Message { get; init; }

    [JsonPropertyName("SubscribeURL")]
    public string? SubscribeUrl { get; init; }

    [JsonPropertyName("Timestamp")]
    public string? Timestamp { get; init; }

    [JsonPropertyName("SignatureVersion")]
    public string? SignatureVersion { get; init; }

    [JsonPropertyName("Signature")]
    public string? Signature { get; set; }

    [JsonPropertyName("SigningCertURL")]
    public string? SigningCertUrl { get; init; }

    /// <summary>
    /// Checks whether a field other than <see cref="Message"/> contains a line break. The signed text separates fields
    /// by line breaks without escaping them, so such a field can absorb its neighbor: moving the subject into the
    /// message id would keep the signature valid and give a captured message a new id.
    /// </summary>
    public bool HasAmbiguousSignedText()
    {
        return hasLineBreak(MessageId)
            || hasLineBreak(Subject)
            || hasLineBreak(SubscribeUrl)
            || hasLineBreak(Timestamp)
            || hasLineBreak(Token)
            || hasLineBreak(TopicArn);

        static bool hasLineBreak(string? value) => value?.Contains('\n', StringComparison.Ordinal) is true;
    }

    /// <summary>
    /// Builds the bytes SNS signs: each signed field's name and value on its own line, in byte order of the names.
    /// </summary>
    public byte[] GetSignedBytes()
    {
        var builder = new StringBuilder();
        append("Message", Message);
        append("MessageId", MessageId);

        if (string.Equals(Type, NotificationType, StringComparison.Ordinal))
        {
            if (Subject is not null)
            {
                append("Subject", Subject);
            }

            append("Timestamp", Timestamp);
        }
        else
        {
            append("SubscribeURL", SubscribeUrl);
            append("Timestamp", Timestamp);
            append("Token", Token);
        }

        append("TopicArn", TopicArn);
        append("Type", Type);

        return Encoding.UTF8.GetBytes(builder.ToString());

        void append(string name, string? value) => builder.Append(name).Append('\n').Append(value).Append('\n');
    }
}

[JsonSerializable(typeof(SnsEnvelope))]
[JsonSerializable(typeof(EmailTrackingNotification))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class SesWebhookJsonSerializerContext : JsonSerializerContext;
