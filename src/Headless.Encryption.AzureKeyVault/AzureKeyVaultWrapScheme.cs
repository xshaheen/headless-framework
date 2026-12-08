// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Security.KeyVault.Keys.Cryptography;

namespace Headless.Encryption.AzureKeyVault;

/// <summary>
/// How one Key Vault key-encryption-key provider wraps: the provider name stored with each key, the wrap algorithm, and
/// the label that separates its context hash from every other provider's.
/// </summary>
internal sealed class AzureKeyVaultWrapScheme
{
    private AzureKeyVaultWrapScheme(string providerName, KeyWrapAlgorithm algorithm, byte[] contextLabel)
    {
        ProviderName = providerName;
        Algorithm = algorithm;
        ContextLabel = contextLabel;
    }

    /// <summary>RSA-OAEP-256 under an RSA key. Wrapping needs only the public key.</summary>
    public static AzureKeyVaultWrapScheme Rsa { get; } =
        new("AzureKeyVault", KeyWrapAlgorithm.RsaOaep256, "headless/kek/akv/v1\0"u8.ToArray());

    /// <summary>AES key wrap (RFC 3394) under an AES-256 key. Wrapping needs the key's wrapKey permission.</summary>
    public static AzureKeyVaultWrapScheme Aes { get; } =
        new("AzureKeyVaultAes", KeyWrapAlgorithm.A256KW, "headless/kek/akv-aes/v1\0"u8.ToArray());

    public string ProviderName { get; }

    public KeyWrapAlgorithm Algorithm { get; }

    public byte[] ContextLabel { get; }
}
