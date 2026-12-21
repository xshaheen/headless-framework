// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;

namespace Headless.Authentication;

/// <summary>Request to mint a signed JWT access token for an active session.</summary>
[PublicAPI]
public sealed record AccessTokenIssueRequest
{
    public required SessionRecord Session { get; init; }
    public VerifiedSubject? Subject { get; init; }
    public bool IsRefresh { get; init; }

    /// <summary>Optional named JWT realm (null uses the default realm).</summary>
    public string? Realm { get; init; }

    /// <summary>Optional per-request access token lifetime override.</summary>
    public TimeSpan? AccessTokenLifetime { get; init; }

    public IReadOnlyList<Claim> AdditionalClaims { get; init; } = [];
}
