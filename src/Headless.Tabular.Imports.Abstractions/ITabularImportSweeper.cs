// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>Expires abandoned staged and previewed tabular imports and removes staged blobs eligible for cleanup.</summary>
public interface ITabularImportSweeper
{
    /// <summary>
    /// Marks up to <paramref name="batchSize" /> expired <see cref="TabularImportStatus.Staged" /> and
    /// <see cref="TabularImportStatus.Previewed" /> runs (plus stalled unleased
    /// <see cref="TabularImportStatus.Confirming" /> runs when <c>TabularImportsOptions.StalledConfirmTimeout</c> is
    /// configured) as <see cref="TabularImportStatus.Expired" /> and deletes staged blobs for expired, cancelled,
    /// failed, and (when <c>TabularImportsOptions.DeleteStagedBlobOnComplete</c> is enabled) completed runs.
    /// </summary>
    ValueTask<TabularImportSweepResult> SweepExpiredAsync(
        int? batchSize = null,
        CancellationToken cancellationToken = default
    );
}
