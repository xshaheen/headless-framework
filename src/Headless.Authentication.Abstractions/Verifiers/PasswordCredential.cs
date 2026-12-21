// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Credential payload for password verification (username, email, or custom identifier + password).</summary>
[PublicAPI]
public sealed record PasswordCredential
{
    /// <summary>User identifier (username, email, or phone depending on the configured user lookup). Ignored if <see cref="SubjectId"/> is set.</summary>
    public string? Identifier { get; init; }

    /// <summary>Optional direct subject/user id lookup (useful for step-up re-authentication of a known user).</summary>
    public string? SubjectId { get; init; }

    /// <summary>Plaintext password to verify.</summary>
    public required string Password { get; init; }
}
