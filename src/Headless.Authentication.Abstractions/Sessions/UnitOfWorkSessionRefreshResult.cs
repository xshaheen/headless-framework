// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Outcome of refreshing a session inside a unit of work. On success the new refresh token is usable only after the unit
/// commits.
/// </summary>
/// <remarks>
/// It carries no access token. After the commit, mint one with <see cref="IAccessTokenIssuer.IssueAsync" />, passing
/// <see cref="Session" />, its <see cref="SessionRecord.Realm" />, and
/// <see cref="AccessTokenIssueRequest.IsRefresh" /> as <see langword="true" />.
/// </remarks>
[PublicAPI]
public sealed record UnitOfWorkSessionRefreshResult
{
    /// <summary>Whether the session was refreshed.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>Why the refresh was refused, or <see langword="null" /> on success.</summary>
    public SessionRefreshFailureReason? FailureReason { get; init; }

    /// <summary>
    /// Whether the refresh returned the current generation's token again, within the grace window, instead of rotating.
    /// </summary>
    public bool ReusedWithinGrace { get; init; }

    /// <summary>
    /// The refreshed session, or the last known session on a refusal after the token was verified.
    /// </summary>
    public SessionRecord? Session { get; init; }

    /// <summary>The session's refresh token on success.</summary>
    public string? RefreshToken { get; init; }

    /// <summary>The detail the guard or an <see cref="ISessionRefreshValidator" /> gave when it refused.</summary>
    public string? RejectionDetail { get; init; }
}
