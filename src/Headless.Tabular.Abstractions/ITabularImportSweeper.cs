// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>Expires abandoned staged and previewed tabular imports and removes their staged blobs.</summary>
[PublicAPI]
public interface ITabularImportSweeper
{
    /// <summary>
    /// Marks up to <paramref name="batchSize" /> expired <see cref="TabularImportStatus.Staged" /> and
    /// <see cref="TabularImportStatus.Previewed" /> runs as <see cref="TabularImportStatus.Expired" /> and deletes
    /// their staged blobs from blob storage.
    /// </summary>
    ValueTask<TabularImportSweepResult> SweepExpiredAsync(
        int? batchSize = null,
        CancellationToken cancellationToken = default
    );
}
