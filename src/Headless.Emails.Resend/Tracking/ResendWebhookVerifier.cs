// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Headless.Checks;

namespace Headless.Emails.Resend.Tracking;

/// <summary>
/// Verifies Resend webhook signatures (Standard Webhooks / Svix v1 HMAC-SHA256) and deserializes
/// <see cref="ResendWebhookEvent"/> payloads with zero third-party dependencies.
/// </summary>
/// <remarks>
/// Resend signs every webhook request using the Standard Webhooks / Svix v1 scheme:
/// <c>HMAC-SHA256(base64_decode(secret_without_whsec_prefix), "{svix-id}.{svix-timestamp}.{raw_body}")</c>,
/// transmitted in the <c>svix-signature</c> header as one or more space-separated <c>v1,&lt;base64&gt;</c>
/// entries. Pass the exact raw UTF-8 request body string (before any JSON re-serialization) to
/// <see cref="Verify"/> or <see cref="TryVerifyAndDeserialize"/>.
/// </remarks>
public static class ResendWebhookVerifier
{
    /// <summary>The webhook message identifier header name (<c>svix-id</c>).</summary>
    public const string SvixIdHeader = "svix-id";

    /// <summary>The webhook Unix-seconds timestamp header name (<c>svix-timestamp</c>).</summary>
    public const string SvixTimestampHeader = "svix-timestamp";

    /// <summary>The webhook signature header name (<c>svix-signature</c>).</summary>
    public const string SvixSignatureHeader = "svix-signature";

    /// <summary>The default replay-protection timestamp tolerance (5 minutes).</summary>
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

    private const string _SecretPrefix = "whsec_";
    private const string _SignatureVersionPrefix = "v1,";

    /// <summary>
    /// Computes the Svix v1 signature header value (<c>v1,&lt;base64&gt;</c>) for a webhook payload.
    /// Useful for signing synthetic webhook payloads in tests.
    /// </summary>
    /// <param name="rawPayload">The exact raw request body string.</param>
    /// <param name="svixId">The <c>svix-id</c> header value.</param>
    /// <param name="svixTimestamp">The <c>svix-timestamp</c> header value (Unix epoch seconds).</param>
    /// <param name="signingSecret">The Resend webhook signing secret (with or without the <c>whsec_</c> prefix).</param>
    /// <returns>The formatted <c>v1,&lt;base64&gt;</c> signature string.</returns>
    /// <exception cref="ArgumentNullException">Any argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="svixId"/>, <paramref name="svixTimestamp"/>, or <paramref name="signingSecret"/> is empty
    /// or white space, or <paramref name="signingSecret"/> is not valid base64 after removing <c>whsec_</c>.
    /// </exception>
    public static string ComputeSignature(string rawPayload, string svixId, string svixTimestamp, string signingSecret)
    {
        Argument.IsNotNull(rawPayload);
        Argument.IsNotNullOrWhiteSpace(svixId);
        Argument.IsNotNullOrWhiteSpace(svixTimestamp);

        var keyBytes = _DecodeSecret(signingSecret);
        var hash = _ComputeHash(keyBytes, rawPayload, svixId, svixTimestamp);

        return _SignatureVersionPrefix + Convert.ToBase64String(hash);
    }

    /// <summary>
    /// Verifies that <paramref name="svixSignature"/> contains a valid Svix v1 HMAC-SHA256 signature for
    /// <paramref name="rawPayload"/> and that <paramref name="svixTimestamp"/> is within the replay tolerance.
    /// </summary>
    /// <param name="rawPayload">The exact raw UTF-8 request body string.</param>
    /// <param name="svixId">The <c>svix-id</c> header value.</param>
    /// <param name="svixTimestamp">The <c>svix-timestamp</c> header value (Unix epoch seconds).</param>
    /// <param name="svixSignature">The <c>svix-signature</c> header value (space-delimited <c>v1,&lt;base64&gt;</c> tokens).</param>
    /// <param name="signingSecret">The Resend webhook signing secret (with or without the <c>whsec_</c> prefix).</param>
    /// <param name="tolerance">
    /// Maximum allowed clock skew between <paramref name="svixTimestamp"/> and now. Defaults to
    /// <see cref="DefaultTolerance"/> (5 minutes). Pass <see cref="TimeSpan.Zero"/> to require exact second match.
    /// </param>
    /// <param name="timeProvider">Optional clock used for timestamp verification. Defaults to <see cref="TimeProvider.System"/>.</param>
    /// <returns><see langword="true"/> when the timestamp is within tolerance and at least one <c>v1</c> signature matches; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="signingSecret"/> is null, blank, or not valid base64.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tolerance"/> is negative.</exception>
    public static bool Verify(
        string? rawPayload,
        string? svixId,
        string? svixTimestamp,
        string? svixSignature,
        string signingSecret,
        TimeSpan? tolerance = null,
        TimeProvider? timeProvider = null
    )
    {
        var keyBytes = _DecodeSecret(signingSecret);
        var effectiveTolerance = tolerance ?? DefaultTolerance;

        if (effectiveTolerance < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(tolerance),
                effectiveTolerance,
                "Webhook timestamp tolerance must not be negative."
            );
        }

        if (
            rawPayload is null
            || string.IsNullOrWhiteSpace(svixId)
            || string.IsNullOrWhiteSpace(svixTimestamp)
            || string.IsNullOrWhiteSpace(svixSignature)
        )
        {
            return false;
        }

        if (
            !long.TryParse(
                svixTimestamp.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var unixSeconds
            )
        )
        {
            return false;
        }

        try
        {
            _ = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        // Compare at whole-second granularity matching svix-timestamp so TimeSpan.Zero accepts an exact-second match.
        var nowUnixSeconds = (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
        var skewSeconds = Math.Abs(nowUnixSeconds - unixSeconds);

        if (skewSeconds > effectiveTolerance.TotalSeconds)
        {
            return false;
        }

        var expectedHash = _ComputeHash(keyBytes, rawPayload, svixId, svixTimestamp);
        Span<byte> candidateBuffer = stackalloc byte[32];

        foreach (
            var token in svixSignature.Split(
                ' ',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
        )
        {
            if (!token.StartsWith(_SignatureVersionPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var encoded = token.AsSpan(_SignatureVersionPrefix.Length);

            if (
                Convert.TryFromBase64Chars(encoded, candidateBuffer, out var bytesWritten)
                && bytesWritten == expectedHash.Length
                && CryptographicOperations.FixedTimeEquals(expectedHash, candidateBuffer[..bytesWritten])
            )
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Verifies the webhook signature and timestamp, then deserializes the payload into a
    /// <see cref="ResendWebhookEvent"/>. Never parses JSON before the signature is verified.
    /// </summary>
    /// <param name="rawPayload">The exact raw UTF-8 request body string.</param>
    /// <param name="svixId">The <c>svix-id</c> header value.</param>
    /// <param name="svixTimestamp">The <c>svix-timestamp</c> header value (Unix epoch seconds).</param>
    /// <param name="svixSignature">The <c>svix-signature</c> header value.</param>
    /// <param name="signingSecret">The Resend webhook signing secret (with or without the <c>whsec_</c> prefix).</param>
    /// <param name="webhookEvent">
    /// When this method returns <see langword="true"/>, contains the verified and deserialized
    /// <see cref="ResendWebhookEvent"/>; otherwise <see langword="null"/>.
    /// </param>
    /// <param name="tolerance">Optional replay-protection timestamp tolerance. Defaults to <see cref="DefaultTolerance"/>.</param>
    /// <param name="timeProvider">Optional clock used for timestamp verification. Defaults to <see cref="TimeProvider.System"/>.</param>
    /// <returns><see langword="true"/> when verification and deserialization both succeed; otherwise <see langword="false"/>.</returns>
    public static bool TryVerifyAndDeserialize(
        string? rawPayload,
        string? svixId,
        string? svixTimestamp,
        string? svixSignature,
        string signingSecret,
        [NotNullWhen(true)] out ResendWebhookEvent? webhookEvent,
        TimeSpan? tolerance = null,
        TimeProvider? timeProvider = null
    )
    {
        webhookEvent = null;

        if (!Verify(rawPayload, svixId, svixTimestamp, svixSignature, signingSecret, tolerance, timeProvider))
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(
                rawPayload!,
                ResendTrackingJsonSerializerContext.Default.ResendWebhookEvent
            );

            if (parsed is null || string.IsNullOrWhiteSpace(parsed.EventType) || parsed.Data is null)
            {
                return false;
            }

            webhookEvent = parsed;

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static byte[] _DecodeSecret(string signingSecret)
    {
        Argument.IsNotNullOrWhiteSpace(signingSecret);

        var rawSecret = signingSecret.StartsWith(_SecretPrefix, StringComparison.Ordinal)
            ? signingSecret[_SecretPrefix.Length..]
            : signingSecret;

        if (string.IsNullOrWhiteSpace(rawSecret))
        {
            throw new ArgumentException("Resend webhook signing secret must not be empty.", nameof(signingSecret));
        }

        try
        {
            return Convert.FromBase64String(rawSecret);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException(
                "Resend webhook signing secret must be valid base64 (with or without the 'whsec_' prefix).",
                nameof(signingSecret),
                ex
            );
        }
    }

    private static byte[] _ComputeHash(byte[] keyBytes, string rawPayload, string svixId, string svixTimestamp)
    {
        var signedContent = $"{svixId}.{svixTimestamp}.{rawPayload}";
        var signedBytes = Encoding.UTF8.GetBytes(signedContent);

        return HMACSHA256.HashData(keyBytes, signedBytes);
    }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ResendWebhookEvent))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class ResendTrackingJsonSerializerContext : JsonSerializerContext;
