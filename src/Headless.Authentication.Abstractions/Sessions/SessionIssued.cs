// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Result of minting a session chain: the stored session view, access token, and counter-derived refresh token.</summary>
[PublicAPI]
public sealed record SessionIssued
{
    public required SessionRecord Session { get; init; }
    public required AccessTokenIssued AccessToken { get; init; }
    public required string RefreshToken { get; init; }
}
