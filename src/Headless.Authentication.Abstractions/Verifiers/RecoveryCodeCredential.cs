// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Credential payload for single-use MFA recovery code verification.</summary>
[PublicAPI]
public sealed record RecoveryCodeCredential
{
    /// <summary>Subject / user identifier whose recovery codes verify <see cref="Code"/>.</summary>
    public required string SubjectId { get; init; }

    /// <summary>Recovery code submitted by the caller (case, whitespace, and hyphens are ignored).</summary>
    public required string Code { get; init; }
}
