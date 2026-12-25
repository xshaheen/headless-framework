// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>Lock-free read API over persisted tabular import runs and progress counts (for APIs and future dashboard views).</summary>
[PublicAPI]
public interface ITabularImportInspector
{
    /// <summary>Reads a single import run in the current tenant scope without taking a row lock.</summary>
    ValueTask<TabularImportRun?> GetAsync(string importId, CancellationToken cancellationToken = default);

    /// <summary>Lists import runs in the current tenant scope, newest first.</summary>
    ValueTask<TabularImportPage> ListAsync(
        TabularImportQuery? query = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Lists the rows a confirmed import skipped or refused, in row-number order. Rows that were written are not listed.
    /// </summary>
    ValueTask<TabularImportRowResultPage> ListRowResultsAsync(
        string importId,
        TabularImportRowResultQuery? query = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns counts per <see cref="TabularImportStatus" /> in the current tenant scope.</summary>
    ValueTask<TabularImportStatusCounts> GetCountsAsync(
        string? importType = null,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Filter and pagination parameters for <see cref="ITabularImportInspector.ListAsync" />.</summary>
[PublicAPI]
public sealed record TabularImportQuery
{
    /// <summary>Optional import type filter.</summary>
    public string? ImportType { get; init; }

    /// <summary>Optional status filter.</summary>
    public TabularImportStatus? Status { get; init; }

    /// <summary>Optional owner filter.</summary>
    public string? OwnerId { get; init; }

    /// <summary>Maximum number of runs returned per page (1..200). Default: 50.</summary>
    public int PageSize { get; init; } = 50;

    /// <summary>Zero-based row offset for paging. Default: 0.</summary>
    public int Offset { get; init; }
}

/// <summary>One page of import runs returned by <see cref="ITabularImportInspector.ListAsync" />.</summary>
[PublicAPI]
public sealed record TabularImportPage
{
    public required IReadOnlyList<TabularImportRun> Items { get; init; }

    public required bool HasMore { get; init; }
}

/// <summary>Run counts grouped by <see cref="TabularImportStatus" /> for dashboard/operator views.</summary>
[PublicAPI]
public sealed record TabularImportStatusCounts
{
    public int Staged { get; init; }

    public int Previewed { get; init; }

    public int Confirming { get; init; }

    public int Completed { get; init; }

    public int Failed { get; init; }

    public int Expired { get; init; }

    public int Cancelled { get; init; }

    public int Total => Staged + Previewed + Confirming + Completed + Failed + Expired + Cancelled;
}

/// <summary>Filter and pagination parameters for <see cref="ITabularImportInspector.ListRowResultsAsync" />.</summary>
[PublicAPI]
public sealed record TabularImportRowResultQuery
{
    /// <summary>Optional outcome filter: <see cref="TabularRowOutcome.Skip" /> or <see cref="TabularRowOutcome.Invalid" />.</summary>
    public TabularRowOutcome? Outcome { get; init; }

    /// <summary>
    /// Returns only rows after this row number. Pass the last returned row number to read the next page. Default: 0.
    /// </summary>
    public int AfterRowNumber { get; init; }

    /// <summary>Page size, clamped to 1-1,000. Default: 100.</summary>
    public int PageSize { get; init; } = 100;
}

/// <summary>One page of <see cref="ITabularImportInspector.ListRowResultsAsync" />.</summary>
[PublicAPI]
public sealed record TabularImportRowResultPage
{
    public required IReadOnlyList<TabularImportRowResult> Items { get; init; }

    public required bool HasMore { get; init; }
}
