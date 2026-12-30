// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.MultiTenancy;
using Headless.Tabular.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Tabular.Pipeline;

/// <summary>
/// Marks expired staged/previewed runs as <see cref="TabularImportStatus.Expired" /> and deletes staged blobs for
/// expired, cancelled, failed, and (when <see cref="TabularImportsOptions.DeleteStagedBlobOnComplete" /> is enabled)
/// completed runs.
/// </summary>
internal sealed class TabularImportSweeper(
    ITabularImportStore store,
    IServiceProvider serviceProvider,
    ICurrentTenant currentTenant,
    IOptionsMonitor<TabularImportsOptions> options,
    ILogger<TabularImportSweeper> logger
) : ITabularImportSweeper
{
    public async ValueTask<TabularImportSweepResult> SweepExpiredAsync(
        int? batchSize = null,
        CancellationToken cancellationToken = default
    )
    {
        var current = options.CurrentValue;
        var limit = batchSize ?? current.SweepBatchSize;
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), limit, "Batch size must be positive.");
        }

        var claim = await store
            .ClaimExpiredForSweepAsync(
                limit,
                current.DeleteStagedBlobOnComplete,
                current.StalledConfirmTimeout,
                cancellationToken
            )
            .ConfigureAwait(false);
        var expiredCount = claim.ExpiredRuns;
        var candidates = claim.Candidates;
        if (candidates.Count == 0)
        {
            return new TabularImportSweepResult
            {
                ExpiredRuns = expiredCount,
                DeletedBlobs = 0,
                FailedBlobDeletes = 0,
            };
        }

        var blobStorage = string.IsNullOrWhiteSpace(current.BlobStoreName)
            ? serviceProvider.GetRequiredService<IBlobStorage>()
            : serviceProvider.GetRequiredKeyedService<IBlobStorage>(current.BlobStoreName);

        var deletedCount = 0;
        var failedCount = 0;
        var failedKeys = new List<TabularImportRunKey>();

        try
        {
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var deleted = false;
                try
                {
                    using var tenantScope = currentTenant.Change(
                        string.IsNullOrEmpty(candidate.Key.TenantId) ? null : candidate.Key.TenantId
                    );

                    await blobStorage.DeleteAsync(candidate.StagedBlob, cancellationToken).ConfigureAwait(false);
                    deleted = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failedCount++;
                    failedKeys.Add(candidate.Key);
                    TabularLog.FailedToDeleteStagedBlob(
                        logger,
                        candidate.StagedBlob.Container,
                        candidate.StagedBlob.Path,
                        ex
                    );
                }

                if (deleted)
                {
                    await store.MarkBlobDeletedAsync(candidate.Key, cancellationToken).ConfigureAwait(false);
                    deletedCount++;
                }
            }
        }
        catch
        {
            if (failedKeys.Count > 0)
            {
                try
                {
                    await store.RecordBlobDeleteFailuresAsync(failedKeys, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    TabularLog.BackgroundSweepFailed(logger, ex);
                }
            }

            throw;
        }

        if (failedKeys.Count > 0)
        {
            await store.RecordBlobDeleteFailuresAsync(failedKeys, cancellationToken).ConfigureAwait(false);
        }

        return new TabularImportSweepResult
        {
            ExpiredRuns = expiredCount,
            DeletedBlobs = deletedCount,
            FailedBlobDeletes = failedCount,
        };
    }
}

/// <summary>
/// Optional background sweep loop driven by <see cref="TabularImportsOptions.SweepInterval" />. Never writes at startup; waits
/// for the first tick and stays idle when <see cref="TabularImportsOptions.SweepInterval" /> is <see langword="null" />.
/// </summary>
internal sealed class TabularImportSweepService(
    ITabularImportSweeper sweeper,
    IOptionsMonitor<TabularImportsOptions> options,
    TimeProvider timeProvider,
    ILogger<TabularImportSweepService> logger
) : BackgroundService
{
    private static readonly TimeSpan _IdleRecheckInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var interval = options.CurrentValue.SweepInterval;
            var delay = interval ?? _IdleRecheckInterval;

            try
            {
                await Task.Delay(delay, timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            if (options.CurrentValue.SweepInterval is null)
            {
                continue;
            }

            try
            {
                await sweeper.SweepExpiredAsync(cancellationToken: stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                TabularLog.BackgroundSweepFailed(logger, ex);
            }
        }
    }
}
