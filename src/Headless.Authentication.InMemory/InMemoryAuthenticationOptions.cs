// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Authentication.InMemory;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures the in-memory authentication challenge and session stores (for development and testing).</summary>
[PublicAPI]
public sealed class InMemoryAuthenticationOptions
{
    /// <summary>Maximum number of challenge entries kept in memory before expired/oldest entries are pruned. Defaults to 50,000.</summary>
    public int MaxChallenges { get; set; } = 50_000;

    /// <summary>Maximum number of session entries kept in memory before expired/oldest entries are pruned. Defaults to 50,000.</summary>
    public int MaxSessions { get; set; } = 50_000;

    /// <summary>Maximum number of TOTP authenticator entries kept in memory. Defaults to 50,000.</summary>
    public int MaxAuthenticators { get; set; } = 50_000;
}

internal sealed class InMemoryAuthenticationOptionsValidator : AbstractValidator<InMemoryAuthenticationOptions>
{
    public InMemoryAuthenticationOptionsValidator()
    {
        RuleFor(x => x.MaxChallenges).GreaterThan(0);
        RuleFor(x => x.MaxSessions).GreaterThan(0);
        RuleFor(x => x.MaxAuthenticators).GreaterThan(0);
    }
}
