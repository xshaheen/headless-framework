// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Credential payload for password verification (username, email, or custom identifier + password).</summary>
[PublicAPI]
public sealed record PasswordCredential
{
    /// <summary>User identifier (username, email, or phone depending on the configured user lookup).</summary>
    public required string Identifier { get; init; }

    /// <summary>Plaintext password to verify.</summary>
    public required string Password { get; init; }
}
