// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Security.Cryptography;
using Headless.Checks;

namespace Headless.PushNotifications.WebPush.Internal;

/// <summary>
/// Validated browser push subscription parsed from <c>PushSubscription.toJSON()</c>.
/// </summary>
internal sealed class WebPushSubscription
{
    private const int _P256dhLength = 65;
    private const int _AuthLength = 16;
    private const byte _UncompressedPointPrefix = 0x04;
    private static readonly IdnMapping _IdnMapping = new();

    private WebPushSubscription(Uri endpoint, string audience, byte[] p256dh, byte[] auth)
    {
        Endpoint = endpoint;
        Audience = audience;
        P256dh = p256dh;
        Auth = auth;
    }

    public Uri Endpoint { get; }

    /// <summary>The RFC 8292 VAPID <c>aud</c> origin (<c>https://host</c> or <c>https://host:port</c>).</summary>
    public string Audience { get; }

    /// <summary>The subscriber's 65-byte uncompressed P-256 public key (<c>0x04 || X || Y</c>).</summary>
    public byte[] P256dh { get; }

    /// <summary>The subscriber's 16-byte authentication secret.</summary>
    public byte[] Auth { get; }

    /// <summary>
    /// Parses and validates a browser <c>PushSubscription.toJSON()</c> string. Never includes the endpoint, keys,
    /// or raw subscription JSON in any thrown exception message or inner exception.
    /// </summary>
    public static WebPushSubscription Parse(string clientIdentifier, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(clientIdentifier, paramName: paramName);

        WebPushSubscriptionJson? payload;

        try
        {
            payload = JsonSerializer.Deserialize(
                clientIdentifier,
                WebPushJsonSerializerContext.Default.WebPushSubscriptionJson
            );
        }
        catch (JsonException)
        {
#pragma warning disable MA0054 // Intentional: JsonException can echo raw subscription JSON containing the endpoint capability URL or keys.
            throw new ArgumentException(
                "The Web Push client identifier must be a valid PushSubscription JSON object.",
                paramName
            );
#pragma warning restore MA0054
        }

        if (payload is null)
        {
            throw new ArgumentException(
                "The Web Push client identifier must be a valid PushSubscription JSON object.",
                paramName
            );
        }

        if (
            string.IsNullOrWhiteSpace(payload.Endpoint)
            || payload.Endpoint.Any(char.IsWhiteSpace)
            || !Uri.TryCreate(payload.Endpoint, UriKind.Absolute, out var endpointUri)
        )
        {
            throw new ArgumentException("The Web Push subscription endpoint must be a valid absolute URI.", paramName);
        }

        if (!string.Equals(endpointUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The Web Push subscription endpoint must use the https scheme.", paramName);
        }

        if (string.IsNullOrWhiteSpace(endpointUri.Host))
        {
            throw new ArgumentException("The Web Push subscription endpoint must include a host.", paramName);
        }

        if (!string.IsNullOrEmpty(endpointUri.UserInfo))
        {
            throw new ArgumentException(
                "The Web Push subscription endpoint must not include user information.",
                paramName
            );
        }

        WebPushEndpointGuard.EnsureAllowedEndpoint(endpointUri, paramName);

        if (payload.Keys is null)
        {
            throw new ArgumentException("The Web Push subscription must include keys (p256dh and auth).", paramName);
        }

        if (
            !WebPushBase64Url.TryDecodeTolerant(payload.Keys.P256dh, out var p256dh)
            || p256dh.Length != _P256dhLength
            || p256dh[0] != _UncompressedPointPrefix
            || !_IsValidP256Point(p256dh)
        )
        {
            throw new ArgumentException(
                "The Web Push subscription p256dh key must be a valid base64url- or base64-encoded 65-byte uncompressed P-256 public key.",
                paramName
            );
        }

        if (!WebPushBase64Url.TryDecodeTolerant(payload.Keys.Auth, out var auth) || auth.Length != _AuthLength)
        {
            throw new ArgumentException(
                "The Web Push subscription auth secret must be a valid base64url- or base64-encoded 16-byte value.",
                paramName
            );
        }

        var audience = _BuildAudience(endpointUri, paramName);

        return new WebPushSubscription(endpointUri, audience, p256dh, auth);
    }

    private static string _BuildAudience(Uri endpointUri, string paramName)
    {
        string host;

        if (endpointUri.HostNameType == UriHostNameType.Dns)
        {
            try
            {
                // RFC 8292 §2 requires the Unicode origin serialization (RFC 6454).
                host = _IdnMapping.GetUnicode(endpointUri.DnsSafeHost).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
#pragma warning disable MA0054 // Intentional: do not echo the endpoint hostname in the inner exception.
                throw new ArgumentException("The Web Push subscription endpoint host is invalid.", paramName);
#pragma warning restore MA0054
            }
        }
        else
        {
            // Uri.Host preserves IPv6 brackets ("[...]").
            host = endpointUri.Host;
        }

        return endpointUri.IsDefaultPort
            ? $"https://{host}"
            : string.Create(CultureInfo.InvariantCulture, $"https://{host}:{endpointUri.Port}");
    }

    private static bool _IsValidP256Point(byte[] uncompressedKey)
    {
        try
        {
            using var key = ECDiffieHellman.Create(
                new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = uncompressedKey[1..33], Y = uncompressedKey[33..65] },
                }
            );
            key.ExportParameters(includePrivateParameters: false);

            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
