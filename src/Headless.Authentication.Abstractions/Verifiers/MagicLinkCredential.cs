// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Credential payload for verifying a single-use magic-link opaque token.</summary>
public sealed record MagicLinkCredential
{
    /// <summary>Self-describing opaque token issued by <see cref="IChallengeService.IssueAsync"/>.</summary>
    public required string Token { get; init; }

    /// <summary>Purpose binding (defaults to <see cref="ChallengePurpose.SignInMagicLink"/>).</summary>
    public string Purpose { get; init; } = ChallengePurpose.SignInMagicLink;

    /// <summary>
    /// The subject's current security stamp, required when the challenge was issued with
    /// <see cref="ChallengeIssueRequest.SubjectStamp"/>. A blank, padded, or over-long value throws <see cref="ArgumentException"/>.
    /// </summary>
    public string? SubjectStamp { get; init; }
}
