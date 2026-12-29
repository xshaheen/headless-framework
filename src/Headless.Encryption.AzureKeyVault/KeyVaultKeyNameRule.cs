// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Encryption.AzureKeyVault;

internal static class KeyVaultKeyNameRule
{
    /// <summary>Key Vault object names: 1 to 127 characters, letters, digits, and dashes.</summary>
    public static IRuleBuilderOptions<T, string> KeyVaultKeyName<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .MaximumLength(127)
            .Matches(@"\A[0-9A-Za-z-]+\z")
            .WithMessage("KeyName must be a Key Vault key name: letters, digits, and dashes.");
}
