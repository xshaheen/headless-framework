// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Credential payload for RFC 6238 TOTP authenticator app verification.</summary>
[PublicAPI]
public sealed record TotpCredential
{
    /// <summary>Subject / user identifier whose authenticator key verifies <see cref="Code"/>.</summary>
    public required string SubjectId { get; init; }

    /// <summary>TOTP passcode submitted by the caller.</summary>
    public required string Code { get; init; }
}
