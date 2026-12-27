// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Tabular.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Tabular.Pipeline;

#pragma warning disable MA0048 // Retention target adapter lives beside its retention service.

/// <summary>
/// Two-phase bounded retention for terminal tabular import runs: deletes any remaining staged blobs inside each run's
/// tenant scope without advancing terminal <c>UpdatedAt</c>, then deletes child row results and parent run rows
/// transactionally.
/// </summary>
internal sealed class TabularImportRetention(
    ITabularImportStore store,
    IServiceProvider serviceProvider,
    ICurrentTenant currentTenant,
    IOptionsMonitor<TabularImportsOptions> options,
    TimeProvider timeProvider,
    ILogger<TabularImportRetention> logger
) : ITabularImportRetention
{
    public async ValueTask<TabularImportRetentionResult> PurgeAsync(CancellationToken cancellationToken = default)
    {
        var current = options.CurrentValue;
        if (current.Retention.Window is not { } window)
        {
            return TabularImportRetentionResult.Empty;
        }

        IBlobStorage? blobStorage = null;
        TabularRetentionCursor? cursor = null;
        var totalDeletedRowResults = 0;
        var totalDeletedBlobs = 0;
        var totalFailedBlobDeletes = 0;

        var drain = await RetentionDrainRunner
            .RunAsync(
                current.Retention,
                async (batchSize, ct) =>
                {
                    var candidates = await store
                        .FindRetentionCandidatesAsync(window, cursor, batchSize, ct)
                        .ConfigureAwait(false);

                    if (candidates.Count == 0)
                    {
                        return new RetentionBatchStep(DeletedCount: 0, HasMoreCandidates: false);
                    }

                    var last = candidates[^1];
                    cursor = new TabularRetentionCursor(last.UpdatedAt, last.Key.TenantId, last.Key.ImportId);

                    var readyKeys = new List<TabularImportRunKey>(candidates.Count);
                    var batchFailedBlobDeletes = 0;

                    foreach (var candidate in candidates)
                    {
                        ct.ThrowIfCancellationRequested();

                        if (candidate.BlobDeleted)
                        {
                            readyKeys.Add(candidate.Key);
                            continue;
                        }

                        blobStorage ??= string.IsNullOrWhiteSpace(current.BlobStoreName)
                            ? serviceProvider.GetRequiredService<IBlobStorage>()
                            : serviceProvider.GetRequiredKeyedService<IBlobStorage>(current.BlobStoreName);

                        try
                        {
                            using var tenantScope = string.IsNullOrEmpty(candidate.Key.TenantId)
                                ? null
                                : currentTenant.Change(candidate.Key.TenantId);

                            await blobStorage.DeleteAsync(candidate.StagedBlob, ct).ConfigureAwait(false);
                            await store.MarkBlobDeletedAsync(candidate.Key, ct).ConfigureAwait(false);
                            totalDeletedBlobs++;
                            readyKeys.Add(candidate.Key);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
#pragma warning disable CA1031, ERP022 // Transient blob-delete failures are counted and logged without PII; failed rows stay intact for the next pass.
                        catch (Exception)
                        {
                            batchFailedBlobDeletes++;
                            totalFailedBlobDeletes++;
                        }
#pragma warning restore CA1031, ERP022
                    }

                    var batchDeletedRuns = 0;
                    if (readyKeys.Count > 0)
                    {
                        var deleted = await store.DeletePurgeableRunsAsync(readyKeys, window, ct).ConfigureAwait(false);
                        batchDeletedRuns = deleted.DeletedRuns;
                        totalDeletedRowResults += deleted.DeletedRowResults;
                    }

                    return new RetentionBatchStep(
                        DeletedCount: batchDeletedRuns,
                        HasMoreCandidates: candidates.Count == batchSize,
                        FailedSideEffects: batchFailedBlobDeletes
                    );
                },
                timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (totalFailedBlobDeletes > 0)
        {
            TabularLog.RetentionBlobDeletesFailed(logger, totalFailedBlobDeletes);
        }

        return new TabularImportRetentionResult
        {
            DeletedRuns = drain.DeletedCount,
            DeletedRowResults = totalDeletedRowResults,
            DeletedBlobs = totalDeletedBlobs,
            FailedBlobDeletes = totalFailedBlobDeletes,
            BatchesExecuted = drain.BatchesExecuted,
            HasMore = drain.HasMore,
        };
    }
}

/// <summary>Registers <see cref="ITabularImportRetention"/> with <see cref="IRetentionRunner"/>.</summary>
internal sealed class TabularImportRetentionTarget(
    ITabularImportRetention retention,
    IOptionsMonitor<TabularImportsOptions> options
) : IRetentionTarget
{
    public const string TargetName = "tabular.imports";

    public string Name => TargetName;

    public bool IsEnabled => options.CurrentValue.Retention.Window is not null;

    public async ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
    {
        var result = await retention.PurgeAsync(cancellationToken).ConfigureAwait(false);
        return new RetentionTargetResult
        {
            DeletedCount = result.DeletedRuns,
            BatchesExecuted = result.BatchesExecuted,
            HasMore = result.HasMore,
            FailedSideEffects = result.FailedBlobDeletes,
        };
    }
}
