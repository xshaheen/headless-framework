// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: factor category enum paired with AuthenticationMethodProof.

/// <summary>
/// Classifies an <see cref="AuthenticationMethodProof"/> so assurance calculation distinguishes independent
/// authentication factors from delivery-channel or key-storage metadata.
/// </summary>
[PublicAPI]
public enum AuthenticationFactorCategory
{
    /// <summary>Category not explicitly supplied; inferred for built-in <see cref="AuthenticationMethodNames"/>.</summary>
    None = 0,

    /// <summary>Something the user knows (e.g., password).</summary>
    Knowledge = 1,

    /// <summary>Something the user has (e.g., OTP, TOTP authenticator, magic link, non-UV passkey).</summary>
    Possession = 2,

    /// <summary>Something the user is (e.g., biometric).</summary>
    Inherence = 3,

    /// <summary>Single authenticator that cryptographically proves multiple factors (e.g., user-verified passkey).</summary>
    MultiFactor = 4,

    /// <summary>
    /// Descriptive or delivery-channel metadata (e.g., <c>sms</c>, <c>email</c>, <c>hwk</c>, <c>swk</c>, <c>mfa</c>);
    /// never counts as an independent factor or elevates assurance on its own.
    /// </summary>
    Metadata = 5,
}

/// <summary>Records when a single authentication factor was proved and the assurance level it provides.</summary>
[PublicAPI]
public sealed record AuthenticationMethodProof
{
    /// <summary>Authentication method reference (<c>amr</c>) identifier, see <see cref="AuthenticationMethodNames"/>.</summary>
    public required string Method { get; init; }

    /// <summary>Assurance level contributed by this factor.</summary>
    public required AssuranceLevel AssuranceLevel { get; init; }

    /// <summary>UTC instant when this factor was proved. Carried across session rotations for step-up checks.</summary>
    public required DateTimeOffset ProvedAt { get; init; }

    /// <summary>
    /// Independent factor category used for multi-factor assurance elevation. Defaults to
    /// <see cref="AuthenticationFactorCategory.None"/> (inferred from built-in method names).
    /// </summary>
    public AuthenticationFactorCategory Category { get; init; }
}
