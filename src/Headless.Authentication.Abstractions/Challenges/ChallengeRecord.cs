// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Stored representation of a verification challenge.</summary>
[PublicAPI]
public sealed record ChallengeRecord
{
    /// <summary>Unique identifier of the challenge.</summary>
    public required Guid ChallengeId { get; init; }

    /// <summary>Optional tenant identifier bound to the challenge, or <see langword="null"/> for host/pre-tenant challenges.</summary>
    public string? TenantId { get; init; }

    /// <summary>Purpose string that binds the challenge to a single flow.</summary>
    public required string Purpose { get; init; }

    /// <summary>Normalized target identifier (email, phone number, or subject id).</summary>
    public required string Target { get; init; }

    /// <summary>Optional subject identifier associated with the challenge.</summary>
    public string? SubjectId { get; init; }

    /// <summary>Number of verification attempts recorded so far.</summary>
    public required int Attempts { get; init; }

    /// <summary>Maximum number of verification attempts allowed before the challenge is exhausted.</summary>
    public required int MaxAttempts { get; init; }

    /// <summary>Store-clock instant at which the challenge was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Store-clock instant at which the challenge expires.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Store-clock instant at which the challenge was consumed, or <see langword="null"/> if still unconsumed.</summary>
    public DateTimeOffset? ConsumedAt { get; init; }

    /// <summary>Store-clock instant at which the challenge was revoked or superseded, or <see langword="null"/> if not revoked.</summary>
    public DateTimeOffset? RevokedAt { get; init; }

    /// <summary>Optional application metadata stored with the challenge.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}
