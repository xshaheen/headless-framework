// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Request parameters for deleting challenges issued to one or more subjects.</summary>
public sealed record ChallengeDeleteRequest
{
    /// <summary>
    /// The subjects whose challenges to delete, matched against <see cref="ChallengeRecord.SubjectId"/>: between one
    /// and <see cref="ChallengeFieldLimits.DeleteSubjectIdsMaxCount"/> distinct ids. A challenge issued without a
    /// subject never matches.
    /// </summary>
    public required IReadOnlyCollection<string> SubjectIds { get; init; }

    /// <summary>
    /// The purpose to match, or <see langword="null"/> to delete challenges of every purpose for those subjects.
    /// </summary>
    public string? Purpose { get; init; }

    /// <summary>The tenant to match, or <see langword="null"/> to match every tenant, as the revoke calls do.</summary>
    public string? TenantId { get; init; }
}
