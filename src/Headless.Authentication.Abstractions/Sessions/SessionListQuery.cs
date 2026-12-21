// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: paginated session history query and result.

/// <summary>Query parameters for listing a subject's active or historical sessions with pagination.</summary>
[PublicAPI]
public sealed record SessionListQuery
{
    public required string SubjectId { get; init; }
    public string? TenantId { get; init; }
    public string? AccountId { get; init; }
    public bool IncludeEnded { get; init; }
    public int Offset { get; init; }
    public int Limit { get; init; } = 50;
}

/// <summary>Paginated slice of a subject's sessions.</summary>
[PublicAPI]
public sealed record SessionPage
{
    public required IReadOnlyList<SessionRecord> Items { get; init; }
    public required int TotalCount { get; init; }
}
