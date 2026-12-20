// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Ambient request details supplied to a credential verifier.</summary>
[PublicAPI]
public sealed record CredentialVerificationContext
{
    /// <summary>Optional tenant identifier; <see langword="null"/> during pre-tenant sign-in.</summary>
    public string? TenantId { get; init; }

    /// <summary>Optional caller IP address.</summary>
    public string? IpAddress { get; init; }

    /// <summary>Optional caller user-agent string.</summary>
    public string? UserAgent { get; init; }

    /// <summary>Optional additional verifier metadata.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    public static CredentialVerificationContext Empty { get; } = new();
}
