// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

#pragma warning disable MA0048 // Companion result record lives beside ITabularImportRetention.

/// <summary>
/// Purges expired terminal tabular import runs (<c>Completed</c>, <c>Failed</c>, <c>Expired</c>, and <c>Cancelled</c>)
/// and their child row results in bounded batches after ensuring each run's staged blob has been deleted.
/// </summary>
/// <remarks>
/// Purging terminal runs also removes their persisted <c>ContentSha256</c> history, so re-uploading a previously
/// imported file after its run has been purged is treated as a new import.
/// </remarks>
[PublicAPI]
public interface ITabularImportRetention
{
    /// <summary>
    /// Executes one bounded retention pass according to <c>TabularImportsOptions.Retention</c>. Returns
    /// <see cref="TabularImportRetentionResult.Empty"/> without querying the store when
    /// <c>Retention.Window</c> is <see langword="null"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the retention pass.</param>
    /// <returns>Counts of deleted runs, child row results, deleted staged blobs, and skipped blob failures.</returns>
    ValueTask<TabularImportRetentionResult> PurgeAsync(CancellationToken cancellationToken = default);
}

/// <summary>Summary returned by one <see cref="ITabularImportRetention.PurgeAsync"/> pass.</summary>
[PublicAPI]
public sealed record TabularImportRetentionResult
{
    /// <summary>An empty pass result representing zero deletions and no remaining work.</summary>
    public static TabularImportRetentionResult Empty { get; } =
        new()
        {
            DeletedRuns = 0,
            DeletedRowResults = 0,
            DeletedBlobs = 0,
            FailedBlobDeletes = 0,
            BatchesExecuted = 0,
            HasMore = false,
        };

    /// <summary>Gets the number of terminal <c>TabularImportRuns</c> rows deleted.</summary>
    public required int DeletedRuns { get; init; }

    /// <summary>Gets the number of child <c>TabularImportRowResults</c> rows deleted.</summary>
    public required int DeletedRowResults { get; init; }

    /// <summary>Gets the number of remaining staged blobs deleted prior to row deletion.</summary>
    public required int DeletedBlobs { get; init; }

    /// <summary>
    /// Gets the number of runs whose staged blob failed to delete transiently and whose database rows were preserved
    /// for retry on a subsequent pass.
    /// </summary>
    public required int FailedBlobDeletes { get; init; }

    /// <summary>Gets the number of bounded batches executed during this pass.</summary>
    public required int BatchesExecuted { get; init; }

    /// <summary>Gets whether more eligible terminal runs may remain for a subsequent pass.</summary>
    public required bool HasMore { get; init; }
}
