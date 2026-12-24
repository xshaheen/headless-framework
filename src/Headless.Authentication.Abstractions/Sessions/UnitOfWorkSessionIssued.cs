// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Result of creating a session inside a unit of work: the session and its refresh token, both usable only after the
/// unit commits.
/// </summary>
/// <remarks>
/// It carries no access token. After the commit, mint one with <see cref="IAccessTokenIssuer.IssueAsync" />, passing
/// <see cref="Session" />, its <see cref="SessionRecord.Realm" />, and the verified subject.
/// </remarks>
[PublicAPI]
public sealed record UnitOfWorkSessionIssued
{
    /// <summary>The created session.</summary>
    public required SessionRecord Session { get; init; }

    /// <summary>The session's first refresh token.</summary>
    public required string RefreshToken { get; init; }
}
