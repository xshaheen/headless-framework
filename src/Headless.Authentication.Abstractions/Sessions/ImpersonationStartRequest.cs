// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;

namespace Headless.Authentication;

/// <summary>Request to start an impersonation session bound to an administrator's session chain.</summary>
[PublicAPI]
public sealed record ImpersonationStartRequest
{
    /// <summary>The administrator's active session chain identifier (bound to the chain, not a single generation).</summary>
    public required Guid ImpersonatorSessionId { get; init; }

    /// <summary>The target subject being impersonated.</summary>
    public required VerifiedSubject TargetSubject { get; init; }

    /// <summary>Required audit reason recorded on the impersonation session.</summary>
    public required string Reason { get; init; }

    /// <summary>Optional duration override for the impersonation session (defaults to configured impersonation lifetime).</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Optional device metadata for the impersonation session.</summary>
    public SessionDeviceMetadata? DeviceMetadata { get; init; }

    /// <summary>Optional extra claims passed to claims enrichment.</summary>
    public IReadOnlyList<Claim> AdditionalClaims { get; init; } = [];
}
