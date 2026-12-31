// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: paginated challenge query and result.

/// <summary>Query parameters for listing the challenges of one purpose issued to one or more subjects.</summary>
public sealed record ChallengeListQuery
{
    /// <summary>The purpose to list. Only challenges issued with this exact purpose match.</summary>
    public required string Purpose { get; init; }

    /// <summary>
    /// The subjects to list, matched against <see cref="ChallengeRecord.SubjectId"/>: between one and
    /// <see cref="ChallengeFieldLimits.ListSubjectIdsMaxCount"/> ids. A challenge issued without a subject never matches.
    /// </summary>
    public required IReadOnlyCollection<string> SubjectIds { get; init; }

    /// <summary>The tenant to match, or <see langword="null"/> to match every tenant, as the revoke calls do.</summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Whether to include challenges that can no longer verify: consumed, revoked, expired on the store clock, or out of
    /// attempts. When <see langword="false"/> (the default), only challenges a correct secret would still verify are
    /// listed.
    /// </summary>
    public bool IncludeEnded { get; init; }

    /// <summary>How many matching challenges to skip.</summary>
    public int Offset { get; init; }

    /// <summary>The page size, from 1 to <see cref="ChallengeFieldLimits.ListLimitMax"/>.</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>Paginated slice of challenges, newest first. The records carry no secret, hash, or subject stamp.</summary>
public sealed record ChallengePage
{
    /// <summary>The challenges on this page, ordered by <see cref="ChallengeRecord.CreatedAt"/> descending.</summary>
    public required IReadOnlyList<ChallengeRecord> Items { get; init; }

    /// <summary>How many challenges match the query across every page.</summary>
    public required int TotalCount { get; init; }
}
