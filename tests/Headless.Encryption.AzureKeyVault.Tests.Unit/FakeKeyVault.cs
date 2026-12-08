// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Azure;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;

namespace Tests;

/// <summary>
/// An in-memory vault behind a substituted <see cref="KeyClient" />, answering wrapKey and unwrapKey as Key Vault does:
/// an AES key takes only AES key wrap and an RSA key only RSA-OAEP-256, a ciphertext that fails the key's integrity check
/// is a 400, and an unknown key or version is a 404.
/// </summary>
/// <remarks>
/// The Lowkey Vault emulator implements no AES key wrap, so the AES path cannot run against it. AES keys here wrap with
/// the BCL's AES key wrap with padding (RFC 5649) in place of the service's RFC 3394 wrap: both authenticate the whole
/// payload, which is the property the provider relies on.
/// </remarks>
public sealed class FakeKeyVault : IDisposable
{
    // Key Vault object names compare case-insensitively.
    private readonly Dictionary<string, List<(string Version, Key Key)>> _keys = new(StringComparer.OrdinalIgnoreCase);

    public FakeKeyVault(string host = "test-vault.vault.azure.net")
    {
        VaultUri = new Uri($"https://{host}/");
        Client = Substitute.For<KeyClient>();
        Client.VaultUri.Returns(VaultUri);
        Client
            .GetCryptographyClient(Arg.Any<string>(), Arg.Any<string?>())
            .Returns(call => _CryptographyClient(call.ArgAt<string>(0), call.ArgAt<string?>(1)));
    }

    public Uri VaultUri { get; }

    public KeyClient Client { get; }

    /// <summary>Gets or sets the status every following call fails with, such as 429 or 403; 0 answers normally.</summary>
    public int FailWith { get; set; }

#pragma warning disable CA2000 // False positive: the vault owns each key it adds and disposes it in Dispose.
    /// <summary>Adds a new version of an AES-256 key named <paramref name="name" /> and returns its version.</summary>
    public string AddAesKey(string name)
    {
        var aes = Aes.Create();
        aes.Key = RandomNumberGenerator.GetBytes(32);

        return _AddVersion(name, new Key(aes, null));
    }

    /// <summary>Adds a new version of an RSA-2048 key named <paramref name="name" /> and returns its version.</summary>
    public string AddRsaKey(string name) => _AddVersion(name, new Key(null, RSA.Create(2048)));
#pragma warning restore CA2000

    /// <summary>Gets the versioned key identifier, as Key Vault returns it in a wrap result.</summary>
    public string KeyId(string name, string version) => new Uri(VaultUri, $"keys/{name}/{version}").ToString();

    /// <summary>Encrypts with the public half of an RSA key version, as anyone who can read the key can.</summary>
    public byte[] EncryptWithPublicKey(string name, string version, byte[] payload)
    {
        using var publicKey = RSA.Create(_Find(name, version)!.Rsa!.ExportParameters(includePrivateParameters: false));

        return publicKey.Encrypt(payload, RSAEncryptionPadding.OaepSHA256);
    }

    public void Dispose()
    {
        foreach (var (_, key) in _keys.Values.SelectMany(static v => v))
        {
            key.Aes?.Dispose();
            key.Rsa?.Dispose();
        }
    }

    private string _AddVersion(string name, Key key)
    {
        var version = Guid.NewGuid().ToString("N");

        if (!_keys.TryGetValue(name, out var versions))
        {
            _keys[name] = versions = [];
        }

        versions.Add((version, key));

        return version;
    }

    private Key? _Find(string name, string? version)
    {
        if (!_keys.TryGetValue(name, out var versions) || versions.Count == 0)
        {
            return null;
        }

        return version is null
            ? versions[^1].Key
            : versions.Find(v => string.Equals(v.Version, version, StringComparison.Ordinal)).Key;
    }

    private CryptographyClient _CryptographyClient(string name, string? version)
    {
        var crypto = Substitute.For<CryptographyClient>();

        crypto
            .WrapKeyAsync(Arg.Any<KeyWrapAlgorithm>(), Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                _Answer(() => _Wrap(name, version, call.ArgAt<KeyWrapAlgorithm>(0), call.ArgAt<byte[]>(1)))
            );
        crypto
            .UnwrapKeyAsync(Arg.Any<KeyWrapAlgorithm>(), Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                _Answer(() => _Unwrap(name, version, call.ArgAt<KeyWrapAlgorithm>(0), call.ArgAt<byte[]>(1)))
            );

        return crypto;
    }

    private Task<T> _Answer<T>(Func<T> answer)
    {
        if (FailWith != 0)
        {
            return Task.FromException<T>(new RequestFailedException(FailWith, "Injected failure.", "Injected", null));
        }

        try
        {
            return Task.FromResult(answer());
        }
        catch (RequestFailedException e)
        {
            return Task.FromException<T>(e);
        }
    }

    private WrapResult _Wrap(string name, string? version, KeyWrapAlgorithm algorithm, byte[] payload)
    {
        var key = _Find(name, version) ?? throw _NotFound(name, version);
        var resolved = version ?? _keys[name][^1].Version;
        var ciphertext = (key, algorithm) switch
        {
            ({ Aes: { } aes }, _) when algorithm == KeyWrapAlgorithm.A256KW => aes.EncryptKeyWrapPadded(payload),
            ({ Rsa: { } rsa }, _) when algorithm == KeyWrapAlgorithm.RsaOaep256 => rsa.Encrypt(
                payload,
                RSAEncryptionPadding.OaepSHA256
            ),
            _ => throw _BadParameter($"The key does not take {algorithm}."),
        };

        return CryptographyModelFactory.WrapResult(KeyId(name, resolved), ciphertext, algorithm);
    }

    private UnwrapResult _Unwrap(string name, string? version, KeyWrapAlgorithm algorithm, byte[] ciphertext)
    {
        var key = _Find(name, version) ?? throw _NotFound(name, version);

        try
        {
            var payload = (key, algorithm) switch
            {
                ({ Aes: { } aes }, _) when algorithm == KeyWrapAlgorithm.A256KW => aes.DecryptKeyWrapPadded(ciphertext),
                ({ Rsa: { } rsa }, _) when algorithm == KeyWrapAlgorithm.RsaOaep256 => rsa.Decrypt(
                    ciphertext,
                    RSAEncryptionPadding.OaepSHA256
                ),
                _ => throw _BadParameter($"The key does not take {algorithm}."),
            };

            return CryptographyModelFactory.UnwrapResult(KeyId(name, version!), payload, algorithm);
        }
        catch (CryptographicException e)
        {
            throw _BadParameter("Unwrap failed: " + e.Message);
        }
    }

    private static RequestFailedException _BadParameter(string message) => new(400, message, "BadParameter", null);

    private static RequestFailedException _NotFound(string name, string? version) =>
        new(404, $"Key '{name}/{version}' was not found.", "KeyNotFound", null);

    private sealed record Key(Aes? Aes, RSA? Rsa);
}
