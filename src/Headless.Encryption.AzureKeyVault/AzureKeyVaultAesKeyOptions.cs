// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Encryption.AzureKeyVault;

/// <summary>Chooses the AES key, in a Key Vault Premium vault or a Managed HSM, that wraps data keys.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class AzureKeyVaultAesKeyOptions
{
    /// <summary>The canonical configuration section path for Azure Key Vault AES key-encryption key options (<c>Headless:Encryption:AzureKeyVaultAes</c>).</summary>
    public const string SectionPath = "Headless:Encryption:AzureKeyVaultAes";

    /// <summary>
    /// Gets or sets the name of an AES-256 key (<c>oct-HSM</c>) in the vault or Managed HSM the registered
    /// <c>KeyClient</c> reaches, with the wrapKey and unwrapKey operations. New data keys are wrapped with the key's
    /// current version; keys wrapped earlier are unwrapped with the exact version that wrapped them. Required.
    /// </summary>
    public string KeyName { get; set; } = string.Empty;
}

internal sealed class AzureKeyVaultAesKeyOptionsValidator : AbstractValidator<AzureKeyVaultAesKeyOptions>
{
    public AzureKeyVaultAesKeyOptionsValidator()
    {
        RuleFor(static x => x.KeyName).KeyVaultKeyName();
    }
}
