// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using FluentValidation;

namespace Headless.Encryption.AzureKeyVault;

internal static partial class KeyVaultKeyNameRule
{
    /// <summary>Key Vault object names: 1 to 127 characters, letters, digits, and dashes.</summary>
    public static IRuleBuilderOptions<T, string> KeyVaultKeyName<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .MaximumLength(127)
            .Matches(_KeyNamePattern)
            .WithMessage("KeyName must be a Key Vault key name: letters, digits, and dashes.");

    [GeneratedRegex(@"\A[0-9A-Za-z-]+\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: Timeout.Infinite)]
    private static partial Regex _KeyNamePattern { get; }
}
