// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Headless.Encryption;

namespace Tests;

/// <summary>
/// Deterministic in-memory AES-256-GCM <see cref="IFieldEncryptor"/> for provider conformance tests that produces real
/// <see cref="EncryptedValue"/> frames bound to <see cref="FieldContext.Purpose"/>, <see cref="FieldContext.Scope"/>,
/// and <see cref="FieldContext.Binding"/>.
/// </summary>
public sealed class TestFieldEncryptor : IFieldEncryptor
{
    private readonly Guid _keyId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private readonly byte[] _masterKey = SHA256.HashData("headless-authentication-test-field-encryptor-key"u8);

    public ValueTask<EncryptedValue> EncryptAsync(
        ReadOnlyMemory<byte> plaintext,
        FieldContext context,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var aad = _BuildAad(context);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[EncryptedValue.TagLength];

        using (var aes = new AesGcm(_masterKey, EncryptedValue.TagLength))
        {
            aes.Encrypt(nonce, plaintext.Span, ciphertext, tag, aad);
        }

        var frame = new byte[EncryptedValue.Overhead + ciphertext.Length];
        frame[0] = EncryptedValue.FormatVersion;
        frame[1] = 0x01;
        _keyId.TryWriteBytes(frame.AsSpan(2, 16), bigEndian: true, out _);
        nonce.CopyTo(frame.AsSpan(18, 12));
        ciphertext.CopyTo(frame.AsSpan(EncryptedValue.HeaderLength));
        tag.CopyTo(frame.AsSpan(EncryptedValue.HeaderLength + ciphertext.Length));

        return ValueTask.FromResult(EncryptedValue.FromBytes(frame));
    }

    public ValueTask<FieldDecryption> DecryptAsync(
        EncryptedValue value,
        FieldContext context,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (value.IsDefault)
        {
            throw new ArgumentException("EncryptedValue cannot be default.", nameof(value));
        }

        var frame = value.Frame.Span;
        var aad = _BuildAad(context);
        var nonce = frame.Slice(18, 12);
        var ciphertextLength = frame.Length - EncryptedValue.Overhead;
        var ciphertext = frame.Slice(EncryptedValue.HeaderLength, ciphertextLength);
        var tag = frame.Slice(EncryptedValue.HeaderLength + ciphertextLength, EncryptedValue.TagLength);
        var plaintext = new byte[ciphertextLength];

        try
        {
            using var aes = new AesGcm(_masterKey, EncryptedValue.TagLength);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        }
        catch (CryptographicException ex)
        {
            throw new FieldDecryptionException(
                FieldDecryptionFailure.AuthenticationFailed,
                "Ciphertext authentication failed for the supplied FieldContext.",
                ex
            );
        }

        return ValueTask.FromResult(new FieldDecryption { Plaintext = plaintext, KeyIsCurrent = true });
    }

    private static byte[] _BuildAad(FieldContext context)
    {
        var purpose = Encoding.UTF8.GetBytes(context.Purpose);
        var scope = Encoding.UTF8.GetBytes(context.Scope ?? string.Empty);
        var binding = context.Binding.Span;

        var aad = new byte[12 + purpose.Length + scope.Length + binding.Length];
        BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan(0, 4), purpose.Length);
        BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan(4, 4), scope.Length);
        BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan(8, 4), binding.Length);

        var offset = 12;
        purpose.CopyTo(aad.AsSpan(offset));
        offset += purpose.Length;
        scope.CopyTo(aad.AsSpan(offset));
        offset += scope.Length;
        binding.CopyTo(aad.AsSpan(offset));

        return aad;
    }
}
