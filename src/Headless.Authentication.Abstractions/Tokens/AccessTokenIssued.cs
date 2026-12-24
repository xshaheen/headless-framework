// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Result of minting a signed JWT access token.</summary>
[PublicAPI]
public sealed record AccessTokenIssued
{
    public required string Token { get; init; }
    public required string TokenId { get; init; }
    public required DateTimeOffset IssuedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required string KeyId { get; init; }
}
