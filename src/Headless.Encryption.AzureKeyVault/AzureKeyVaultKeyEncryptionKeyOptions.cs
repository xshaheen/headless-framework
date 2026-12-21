// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Encryption.AzureKeyVault;

/// <summary>Chooses the Key Vault RSA key that wraps data keys.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class AzureKeyVaultKeyEncryptionKeyOptions
{
    /// <summary>The canonical configuration section path for Azure Key Vault RSA key-encryption key options (<c>Headless:Encryption:AzureKeyVault</c>).</summary>
    public const string SectionPath = "Headless:Encryption:AzureKeyVault";

    /// <summary>
    /// Gets or sets the name of an RSA key (2048 or 3072 bits) in the vault the registered <c>KeyClient</c> reaches,
    /// with the wrapKey and unwrapKey operations. New data keys are wrapped with the key's current version; keys
    /// wrapped earlier are unwrapped with the exact version that wrapped them. Required.
    /// </summary>
    public string KeyName { get; set; } = string.Empty;
}

internal sealed class AzureKeyVaultKeyEncryptionKeyOptionsValidator
    : AbstractValidator<AzureKeyVaultKeyEncryptionKeyOptions>
{
    public AzureKeyVaultKeyEncryptionKeyOptionsValidator()
    {
        RuleFor(static x => x.KeyName).KeyVaultKeyName();
    }
}
