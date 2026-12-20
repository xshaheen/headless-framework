// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Result of recording step-up factor proofs on an active session.</summary>
[PublicAPI]
public sealed record SessionStepUpResult
{
    public required SessionRecord Session { get; init; }
    public required AccessTokenIssued AccessToken { get; init; }
}
