// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Checks;
using Headless.Encryption;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>
/// Configures encrypted RFC 6238 TOTP authenticator enrollment, verification drift, and single-use recovery codes.
/// </summary>
public sealed class TotpOptions
{
    /// <summary>Default <see cref="IFieldEncryptor"/> purpose string for TOTP shared secrets.</summary>
    public const string DefaultEncryptionPurpose = "Headless.Authentication.TotpSecret";

    /// <summary>Default issuer label embedded in <c>otpauth://totp/...</c> provisioning URIs.</summary>
    public string Issuer { get; set; } = "Headless";

    /// <summary>How long an unconfirmed pending TOTP setup remains valid before expiring. Defaults to 15 minutes.</summary>
    public TimeSpan SetupLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Number of 30-second time steps accepted on either side of the current step to tolerate minor clock drift.
    /// Defaults to 1 (±30 seconds).
    /// </summary>
    public int AllowedDriftSteps { get; set; } = 1;

    /// <summary>Number of single-use recovery codes generated on confirmation or regeneration. Defaults to 10.</summary>
    public int RecoveryCodeCount { get; set; } = 10;

    /// <summary>Total character length (excluding hyphens) of each recovery code. Defaults to 16 (80 bits of entropy).</summary>
    public int RecoveryCodeLength { get; set; } = 16;

    /// <summary>Number of characters per hyphen-separated group when formatting recovery codes. Defaults to 4.</summary>
    public int RecoveryCodeGroupLength { get; set; } = 4;

    /// <summary>
    /// Stable <see cref="FieldContext.Purpose"/> used with <see cref="IFieldEncryptor"/> when encrypting TOTP secrets.
    /// Changing this value renders previously stored TOTP secrets undecryptable.
    /// </summary>
    public string EncryptionPurpose { get; set; } = DefaultEncryptionPurpose;

    /// <summary>
    /// <see cref="FieldContext.Scope"/> used with <see cref="IFieldEncryptor"/> when encrypting TOTP secrets.
    /// Defaults to <see cref="FieldContext.HostScope"/> so subject authenticators work across tenants while remaining
    /// authenticated-bound to each subject id.
    /// </summary>
    public string EncryptionScope { get; set; } = FieldContext.HostScope;
}

internal sealed class TotpOptionsValidator : AbstractValidator<TotpOptions>
{
    public TotpOptionsValidator()
    {
        RuleFor(x => x.Issuer)
            .NotEmpty()
            .MaximumLength(128)
            .Must(static value => !string.IsNullOrWhiteSpace(value) && !value.Contains(':', StringComparison.Ordinal))
            .WithMessage("TotpOptions.Issuer must be non-empty and must not contain ':'.");
        RuleFor(x => x.SetupLifetime)
            .GreaterThanOrEqualTo(TimeSpan.FromMicroseconds(1))
            .LessThanOrEqualTo(TimeSpan.FromHours(24));
        RuleFor(x => x.AllowedDriftSteps).InclusiveBetween(0, TotpAlgorithm.MaxAllowedDriftSteps);
        RuleFor(x => x.RecoveryCodeCount).InclusiveBetween(1, 32);
        RuleFor(x => x.RecoveryCodeLength).InclusiveBetween(12, 32);
        RuleFor(x => x.RecoveryCodeGroupLength).InclusiveBetween(2, 8).LessThanOrEqualTo(x => x.RecoveryCodeLength);
        RuleFor(x => x.EncryptionPurpose)
            .NotEmpty()
            .Must(static value => !string.IsNullOrWhiteSpace(value))
            .WithMessage("TotpOptions.EncryptionPurpose is required.");
        RuleFor(x => x.EncryptionScope)
            .NotNull()
            .MaximumLength(DataKeyFieldLimits.ScopeMaxLength)
            .Must(static scope =>
            {
                if (scope is null)
                {
                    return false;
                }

                if (scope.Length == 0)
                {
                    return true;
                }

                try
                {
                    Argument.IsPortableKey(scope);
                    return true;
                }
                catch (ArgumentException)
                {
                    return false;
                }
            })
            .WithMessage(
                "TotpOptions.EncryptionScope must be empty (HostScope) or a valid portable key without leading/trailing whitespace, NUL, or unpaired surrogates."
            );
    }
}
