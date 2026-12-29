// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Authentication.Identity;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures ASP.NET Core Identity credential verifiers.</summary>
public sealed class IdentityVerifierOptions
{
    /// <summary>Whether failed password verifications increment Identity lockout counters. Defaults to <see langword="true"/>.</summary>
    public bool LockoutOnPasswordFailure { get; set; } = true;

    /// <summary>Whether password lookup falls back to <c>FindByEmailAsync</c> when <c>FindByNameAsync</c> returns null. Defaults to <see langword="true"/>.</summary>
    public bool AllowEmailLookup { get; set; } = true;

    /// <summary>Whether TOTP verification guards against code replay inside the validity window. Defaults to <see langword="true"/>.</summary>
    public bool EnableTotpReplayProtection { get; set; } = true;

    /// <summary>Window during which an accepted TOTP code cannot be replayed for the same subject. Defaults to 150 seconds.</summary>
    public TimeSpan TotpReplayWindow { get; set; } = TimeSpan.FromSeconds(150);

    /// <summary>Maximum number of replay entries retained in the default in-memory TOTP replay guard. Defaults to 50,000.</summary>
    public int MaxInMemoryTotpReplayEntries { get; set; } = 50_000;
}

internal sealed class IdentityVerifierOptionsValidator : AbstractValidator<IdentityVerifierOptions>
{
    public IdentityVerifierOptionsValidator()
    {
        RuleFor(x => x.TotpReplayWindow)
            .GreaterThanOrEqualTo(TimeSpan.FromMicroseconds(1))
            .LessThanOrEqualTo(TimeSpan.FromMinutes(15));
        RuleFor(x => x.MaxInMemoryTotpReplayEntries).GreaterThan(0);
    }
}
