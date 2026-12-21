// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Mints signed JWT access tokens for sessions managed by Headless.</summary>
[PublicAPI]
public interface IAccessTokenIssuer
{
    /// <summary>Mints a signed JWT access token carrying standard claims, session binding, assurance, and enriched claims.</summary>
    Task<AccessTokenIssued> IssueAsync(AccessTokenIssueRequest request, CancellationToken cancellationToken = default);
}
