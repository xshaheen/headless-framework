// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Security.Cryptography;
using Azure;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using Headless.Checks;

namespace Headless.Encryption.AzureKeyVault;

/// <summary>
/// Wraps data keys under a Key Vault key with the scheme's algorithm. Neither RSA-OAEP nor AES key wrap takes
/// associated data, so the wrapped payload is the data key followed by a SHA-256 of its context (scope, id, kind, version),
/// checked on unwrap: a wrapped key moved to another row, or renumbered, fails to unwrap.
/// </summary>
/// <remarks>
/// Under <see cref="AzureKeyVaultWrapScheme.Rsa" /> the binding cannot stop someone who holds the public key from
/// wrapping a key they chose. Under <see cref="AzureKeyVaultWrapScheme.Aes" /> only an identity with the AES key's
/// wrapKey permission can produce a payload that unwraps, and unwrap always asks for AES key wrap, so a stored key whose
/// id names an RSA key is refused by the service.
/// </remarks>
internal sealed class AzureKeyVaultKeyEncryptionKeyProvider(
    KeyClient client,
    string keyName,
    AzureKeyVaultWrapScheme scheme
) : IKeyEncryptionKeyProvider
{
    private const int _DataKeyLength = 32;
    private const int _ContextHashLength = 32;

    private readonly KeyClient _client = Argument.IsNotNull(client);
    private readonly string _keyName = Argument.IsNotNullOrWhiteSpace(keyName);
    private readonly AzureKeyVaultWrapScheme _scheme = Argument.IsNotNull(scheme);

    public string Name => _scheme.ProviderName;

    public async ValueTask<WrappedDataKey> WrapAsync(
        ReadOnlyMemory<byte> dataKey,
        KeyWrapContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);
        Argument.IsTrue(dataKey.Length == _DataKeyLength, $"A data key is {_DataKeyLength} bytes.", nameof(dataKey));

        var payload = new byte[_DataKeyLength + _ContextHashLength];

        try
        {
            dataKey.Span.CopyTo(payload);
            SHA256.HashData(
                KeyWrapContextEncoding.Encode(_scheme.ContextLabel, context),
                payload.AsSpan(_DataKeyLength)
            );

            var result = await _client
                .GetCryptographyClient(_keyName)
                .WrapKeyAsync(_scheme.Algorithm, payload, cancellationToken)
                .ConfigureAwait(false);

            // The result names the exact key version that wrapped, which unwrap must use after a key rotation.
            return new WrappedDataKey { KekId = result.KeyId, Ciphertext = result.EncryptedKey };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    public async ValueTask<byte[]> UnwrapAsync(
        WrappedDataKey wrapped,
        KeyWrapContext context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(wrapped);
        Argument.IsNotNull(context);

        var identifier = _ParseKekId(wrapped.KekId);
        UnwrapResult result;

        try
        {
            result = await _client
                .GetCryptographyClient(identifier.Name, identifier.Version)
                .UnwrapKeyAsync(_scheme.Algorithm, wrapped.Ciphertext, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RequestFailedException e) when (e.Status is 400 or 404)
        {
            // 400: the ciphertext fails the key's integrity check, or the key's type does not take this algorithm.
            // 404: the key or version is gone. Both are faults of the stored key, not of the service, so they surface
            // as the interface's CryptographicException; auth, throttling, and outages stay RequestFailedException.
            throw new CryptographicException(
                $"Key Vault refused to unwrap with '{wrapped.KekId}' under {_scheme.Algorithm} "
                    + $"({e.Status.ToString(CultureInfo.InvariantCulture)} {e.ErrorCode ?? "no error code"}): the "
                    + "wrapped key was changed, or that version is not a usable version of this provider's key.",
                e
            );
        }

        var payload = result.Key;
        Span<byte> expected = stackalloc byte[_ContextHashLength];

        try
        {
            SHA256.HashData(KeyWrapContextEncoding.Encode(_scheme.ContextLabel, context), expected);

            if (
                payload.Length != _DataKeyLength + _ContextHashLength
                || !CryptographicOperations.FixedTimeEquals(payload.AsSpan(_DataKeyLength), expected)
            )
            {
                throw new CryptographicException(
                    "The unwrapped data key does not belong to this scope, id, kind, and version; the wrapped key was moved or "
                        + "changed."
                );
            }

            return payload[.._DataKeyLength];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private KeyVaultKeyIdentifier _ParseKekId(string kekId)
    {
        if (
            !Uri.TryCreate(kekId, UriKind.Absolute, out var uri)
            || !KeyVaultKeyIdentifier.TryCreate(uri, out var identifier)
            || identifier.Version is null
        )
        {
            throw new CryptographicException(
                $"The wrapped data key names '{kekId}', which is not a versioned Key Vault key identifier."
            );
        }

        if (!string.Equals(identifier.VaultUri.Host, _client.VaultUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            throw new CryptographicException(
                $"The wrapped data key was wrapped in vault '{identifier.VaultUri.Host}', but the registered KeyClient "
                    + $"reaches '{_client.VaultUri.Host}'."
            );
        }

        // Only versions of the configured key unwrap. Any other key the identity can use in the same vault (another
        // application's AES key in a shared Managed HSM, say) would let someone with wrapKey on it and write access to
        // the key table plant a data key here. Key Vault object names compare case-insensitively.
        if (!string.Equals(identifier.Name, _keyName, StringComparison.OrdinalIgnoreCase))
        {
            throw new CryptographicException(
                $"The wrapped data key was wrapped by key '{identifier.Name}', but this provider uses key '{_keyName}'. "
                    + "Rotate by adding versions of the configured key."
            );
        }

        return identifier;
    }
}
