// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Credential payload for verifying a single-use magic-link opaque token.</summary>
[PublicAPI]
public sealed record MagicLinkCredential
{
    /// <summary>Self-describing opaque token issued by <see cref="IChallengeService.IssueAsync"/>.</summary>
    public required string Token { get; init; }

    /// <summary>Purpose binding (defaults to <see cref="ChallengePurpose.SignInMagicLink"/>).</summary>
    public string Purpose { get; init; } = ChallengePurpose.SignInMagicLink;
}
