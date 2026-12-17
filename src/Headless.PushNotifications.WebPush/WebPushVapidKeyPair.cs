// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.PushNotifications.WebPush.Internal;

namespace Headless.PushNotifications.WebPush;

/// <summary>
/// A NIST P-256 VAPID application-server key pair encoded as unpadded base64url strings ready for
/// <see cref="WebPushOptions"/> and browser <c>PushManager.subscribe({ applicationServerKey })</c>.
/// </summary>
[PublicAPI]
public sealed record WebPushVapidKeyPair
{
    private const int _CoordinateLength = 32;
    private const int _UncompressedPublicKeyLength = 65;
    private const byte _UncompressedPointPrefix = 0x04;

    private WebPushVapidKeyPair(string publicKey, string privateKey)
    {
        PublicKey = publicKey;
        PrivateKey = privateKey;
    }

    /// <summary>
    /// Gets the unpadded base64url-encoded 65-byte uncompressed P-256 public key (<c>0x04 || X(32) || Y(32)</c>).
    /// </summary>
    public string PublicKey { get; }

    /// <summary>
    /// Gets the unpadded base64url-encoded 32-byte P-256 private scalar.
    /// </summary>
    /// <remarks>Contains sensitive private key material; store in a secret manager and never log or serialize it.</remarks>
    [JsonIgnore]
    public string PrivateKey { get; }

    /// <summary>
    /// Generates a fresh NIST P-256 VAPID key pair with fixed-width 32-byte coordinate left-padding.
    /// </summary>
    /// <remarks>
    /// Generate once during provisioning and persist the pair in configuration/secret storage; generating a new pair
    /// on every host restart invalidates all existing browser push subscriptions bound to the previous public key.
    /// </remarks>
    public static WebPushVapidKeyPair Generate()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(includePrivateParameters: true);

        Span<byte> publicKeyBytes = stackalloc byte[_UncompressedPublicKeyLength];
        Span<byte> privateKeyBytes = stackalloc byte[_CoordinateLength];

        try
        {
            publicKeyBytes.Clear();
            privateKeyBytes.Clear();

            var x = parameters.Q.X!;
            var y = parameters.Q.Y!;
            var d = parameters.D!;

            publicKeyBytes[0] = _UncompressedPointPrefix;
            x.CopyTo(publicKeyBytes[(1 + (_CoordinateLength - x.Length))..]);
            y.CopyTo(publicKeyBytes[(1 + _CoordinateLength + (_CoordinateLength - y.Length))..]);
            d.CopyTo(privateKeyBytes[(_CoordinateLength - d.Length)..]);

            return new WebPushVapidKeyPair(
                WebPushBase64Url.Encode(publicKeyBytes),
                WebPushBase64Url.Encode(privateKeyBytes)
            );
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKeyBytes);

            if (parameters.D is not null)
            {
                CryptographicOperations.ZeroMemory(parameters.D);
            }
        }
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return "WebPushVapidKeyPair { PublicKey = [REDACTED], PrivateKey = [REDACTED] }";
    }
}
