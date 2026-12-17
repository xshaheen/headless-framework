// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Headless.PushNotifications.WebPush.Internal;

/// <summary>
/// Encrypts Web Push payloads using the <c>aes128gcm</c> content coding (RFC 8291 and RFC 8188).
/// </summary>
internal static class WebPushPayloadEncryptor
{
    private const int _SaltLength = 16;
    private const int _KeyIdLength = 65;
    private const int _HeaderLength = _SaltLength + 4 + 1 + _KeyIdLength; // 86 bytes
    private const int _TagLength = 16;
    private const int _CekLength = 16;
    private const int _NonceLength = 12;
    private const int _IkmLength = 32;
    private const int _PrkLength = 32;
    private const int _DefaultRecordSize = 4096;
    private const byte _FinalRecordDelimiter = 0x02;
    private const byte _UncompressedPointPrefix = 0x04;

    private static ReadOnlySpan<byte> WebPushInfoPrefix => "WebPush: info\0"u8;
    private static ReadOnlySpan<byte> CekInfo => "Content-Encoding: aes128gcm\0"u8;
    private static ReadOnlySpan<byte> NonceInfo => "Content-Encoding: nonce\0"u8;

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> for <paramref name="subscription"/> using a fresh ephemeral P-256
    /// key pair and a random 16-byte salt.
    /// </summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, WebPushSubscription subscription)
    {
        using var ephemeralKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        Span<byte> salt = stackalloc byte[_SaltLength];
        RandomNumberGenerator.Fill(salt);

        return Encrypt(plaintext, subscription.P256dh, subscription.Auth, ephemeralKey, salt);
    }

    /// <summary>
    /// Deterministic RFC 8291 encryption overload accepting caller-supplied ephemeral key and salt, used by RFC 8291
    /// Appendix A test vectors.
    /// </summary>
    internal static byte[] Encrypt(
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> userAgentPublicKey,
        ReadOnlySpan<byte> authSecret,
        ECDiffieHellman applicationServerKey,
        ReadOnlySpan<byte> salt
    )
    {
        Span<byte> asPublicKey = stackalloc byte[_KeyIdLength];
        _ExportUncompressedPublicKey(applicationServerKey, asPublicKey);

        using var uaKey = ECDiffieHellman.Create(
            new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = userAgentPublicKey.Slice(1, 32).ToArray(),
                    Y = userAgentPublicKey.Slice(33, 32).ToArray(),
                },
            }
        );

        var ecdhSecret = applicationServerKey.DeriveRawSecretAgreement(uaKey.PublicKey);
        Span<byte> prkKey = stackalloc byte[_PrkLength];
        Span<byte> keyInfo = stackalloc byte[WebPushInfoPrefix.Length + _KeyIdLength + _KeyIdLength];
        Span<byte> ikm = stackalloc byte[_IkmLength];
        Span<byte> prk = stackalloc byte[_PrkLength];
        Span<byte> cek = stackalloc byte[_CekLength];
        Span<byte> nonce = stackalloc byte[_NonceLength];

        var paddedPlaintext = new byte[plaintext.Length + 1];

        try
        {
            // RFC 8291 Section 3.3: combine ECDH secret with subscriber authentication secret.
            HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, authSecret, prkKey);

            WebPushInfoPrefix.CopyTo(keyInfo);
            userAgentPublicKey.CopyTo(keyInfo[WebPushInfoPrefix.Length..]);
            asPublicKey.CopyTo(keyInfo[(WebPushInfoPrefix.Length + _KeyIdLength)..]);

            HKDF.Expand(HashAlgorithmName.SHA256, prkKey, ikm, keyInfo);

            // RFC 8291 Section 3.4 & RFC 8188 Section 2.2/2.3: derive CEK and nonce from IKM and salt.
            HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt, prk);
            HKDF.Expand(HashAlgorithmName.SHA256, prk, cek, CekInfo);
            HKDF.Expand(HashAlgorithmName.SHA256, prk, nonce, NonceInfo);

            // RFC 8188 Section 2: single final record padded with the 0x02 delimiter octet.
            plaintext.CopyTo(paddedPlaintext);
            paddedPlaintext[^1] = _FinalRecordDelimiter;

            // RFC 8291 Section 4 / RFC 8188: rs must strictly exceed the encrypted record length (plaintext + 1 + 16).
            var ciphertextAndTagLength = checked(paddedPlaintext.Length + _TagLength);
            var recordSize = checked((uint)Math.Max(_DefaultRecordSize, ciphertextAndTagLength + 1));

            var output = new byte[checked(_HeaderLength + ciphertextAndTagLength)];
            var outputSpan = output.AsSpan();

            // RFC 8188 Section 2.1 header: salt(16) || rs(4, BE) || idlen(1 = 65) || keyid(65)
            salt.CopyTo(outputSpan);
            BinaryPrimitives.WriteUInt32BigEndian(outputSpan[_SaltLength..], recordSize);
            outputSpan[_SaltLength + 4] = _KeyIdLength;
            asPublicKey.CopyTo(outputSpan[(_SaltLength + 5)..]);

            var ciphertextSpan = outputSpan.Slice(_HeaderLength, paddedPlaintext.Length);
            var tagSpan = outputSpan.Slice(_HeaderLength + paddedPlaintext.Length, _TagLength);

            using var aesGcm = new AesGcm(cek, _TagLength);
            aesGcm.Encrypt(nonce, paddedPlaintext, ciphertextSpan, tagSpan);

            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ecdhSecret);
            CryptographicOperations.ZeroMemory(prkKey);
            CryptographicOperations.ZeroMemory(ikm);
            CryptographicOperations.ZeroMemory(prk);
            CryptographicOperations.ZeroMemory(cek);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(paddedPlaintext);
        }
    }

    private static void _ExportUncompressedPublicKey(ECDiffieHellman key, Span<byte> destination)
    {
        var parameters = key.ExportParameters(includePrivateParameters: false);
        var x = parameters.Q.X!;
        var y = parameters.Q.Y!;

        destination.Clear();
        destination[0] = _UncompressedPointPrefix;
        x.CopyTo(destination[(1 + (32 - x.Length))..]);
        y.CopyTo(destination[(33 + (32 - y.Length))..]);
    }
}
