// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Request to issue a new purpose-bound, hashed, expiring, single-use verification challenge.</summary>
public sealed record ChallengeIssueRequest
{
    /// <summary>Purpose string that binds this challenge to a single flow (see <see cref="ChallengePurpose"/>).</summary>
    public required string Purpose { get; init; }

    /// <summary>Target identifier (e.g., normalized email, phone number, or user id).</summary>
    public required string Target { get; init; }

    /// <summary>Optional tenant identifier; may be <see langword="null"/> during pre-tenant sign-in.</summary>
    public string? TenantId { get; init; }

    /// <summary>Optional subject identifier associated with the challenge.</summary>
    public string? SubjectId { get; init; }

    /// <summary>
    /// Optional current security stamp of the subject. When set, the challenge verifies only while the caller supplies
    /// the same stamp, so a code requested before a password reset or a two-step change stops working. An ASP.NET Core
    /// Identity lockout does not change the stamp, so check for a lockout separately. Only a hash of the stamp is stored. A blank value throws instead of issuing an unbound challenge.
    /// </summary>
    public string? SubjectStamp { get; init; }

    /// <summary>Optional lifetime override; when <see langword="null"/>, the configured default applies.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>Optional attempt-cap override; when <see langword="null"/>, the configured default applies.</summary>
    public int? MaxAttempts { get; init; }

    /// <summary>Kind of secret to generate (numeric OTP code or high-entropy opaque token).</summary>
    public ChallengeSecretKind SecretKind { get; init; } = ChallengeSecretKind.NumericCode;

    /// <summary>
    /// Optional length override: digit count for <see cref="ChallengeSecretKind.NumericCode"/> or random byte count for
    /// <see cref="ChallengeSecretKind.OpaqueToken"/>.
    /// </summary>
    public int? SecretLength { get; init; }

    /// <summary>
    /// When <see langword="true"/>, revokes earlier unconsumed challenges for the same <see cref="Purpose"/>,
    /// <see cref="Target"/>, and <see cref="TenantId"/> before creating the new one.
    /// </summary>
    public bool InvalidateExistingForTarget { get; init; } = true;

    /// <summary>
    /// When <see langword="true"/>, revokes earlier unconsumed challenges for the same <see cref="Purpose"/>,
    /// <see cref="SubjectId"/>, and <see cref="TenantId"/>, whatever their target, in the same store operation that
    /// creates the new one. Requires <see cref="SubjectId"/>.
    /// </summary>
    public bool InvalidateExistingForSubject { get; init; }

    /// <summary>Optional application metadata persisted with the challenge and returned upon verification.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}
